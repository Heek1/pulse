using System.Reflection;

namespace Pulse.Llm;

/// <summary>
/// Pulse: observability for LLM applications.
/// <code>
/// PulseSdk.Init(new PulseOptions { ApiKey = "pk_..." }); // or set PULSE_API_KEY
///
/// await PulseSdk.TraceAsync(new PulseTraceOptions { Name = "answer_ticket", UserRef = "user-42" }, async trace =>
/// {
///     var documents = await PulseSdk.SpanAsync("search", PulseSpanKind.Retrieval, span => SearchAsync(question));
///     // ...
/// });
/// </code>
/// Until <see cref="Init"/> is called with an API key every span is a no-op, so
/// instrumented code runs unchanged in tests and local tools. Nothing here throws into
/// your application because Pulse is down or misconfigured.
/// </summary>
public static class PulseSdk
{
    private static PulseClient _active = new(Config.Disabled);
    private static int _exitHook;

    /// <summary>The SDK's version, such as <c>0.1.0</c>.</summary>
    public static string Version { get; } = ReadVersion();

    /// <summary>The span of the code that is running, if any. It follows your code across <c>await</c>.</summary>
    public static PulseSpan? CurrentSpan => Tracer.Current;

    /// <summary>
    /// The id of the trace that is running, to hand out with its answer so that
    /// <see cref="Feedback"/> can say later what the user thought of it.
    /// <see langword="null"/> outside a trace, and when the trace is not recorded: Pulse is
    /// off, or sampling left it out.
    /// </summary>
    public static string? CurrentTraceId =>
        Tracer.Current is { Sampled: true } span && Active.Tracer.Recording ? span.TraceId : null;

    internal static PulseClient Active => Volatile.Read(ref _active);

    /// <summary>
    /// Configures Pulse for this process. Options override <c>PULSE_*</c> environment
    /// variables. Calling <see cref="Init"/> again replaces the previous configuration.
    /// Spans still queued are sent when the process exits; call
    /// <see cref="ShutdownAsync"/> before ending it any other way.
    /// </summary>
    /// <param name="options">The configuration; the environment and defaults when <see langword="null"/>.</param>
    /// <exception cref="ArgumentException">An option cannot work, such as a sample rate above 1.</exception>
    public static void Init(PulseOptions? options = null)
    {
        var config = Config.Resolve(options);
        Log.Use(options?.Logger);
        Replace(new PulseClient(config));
        if (config.Enabled && config.ApiKey is null)
        {
            Log.Warn("no API key (set PULSE_API_KEY); spans will not be sent");
        }
        else if (config.Enabled && config.ApiKey is not null && !Config.IsSendableApiKey(config.ApiKey))
        {
            // Never log the key itself: it is a secret.
            Log.Warn("the API key contains spaces or invisible characters, often left by copying and pasting; copy it again. Spans will not be sent");
        }

        if (Interlocked.Exchange(ref _exitHook, 1) == 0)
        {
            AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
        }
    }

    /// <summary>
    /// Runs <paramref name="run"/> as a trace: a root span that every span started inside
    /// it, across <c>await</c>, belongs to. The span ends when the task completes; an
    /// exception marks it failed and reaches you unchanged. Inside another trace this
    /// starts a child span.
    /// </summary>
    /// <param name="name">Shown in the list of requests.</param>
    /// <param name="run">The work, given the trace's span.</param>
    public static Task TraceAsync(string name, Func<PulseSpan, Task> run) => TraceAsync(new PulseTraceOptions { Name = name }, run);

    /// <summary>Runs <paramref name="run"/> as a trace described by <paramref name="options"/>.</summary>
    /// <param name="options">The trace's name, user and session references, tags and metadata.</param>
    /// <param name="run">The work, given the trace's span.</param>
    public static Task TraceAsync(PulseTraceOptions options, Func<PulseSpan, Task> run)
    {
        ArgumentNullException.ThrowIfNull(options);
        var name = options.Name ?? "trace";
        return RunAsync(name, options.Kind, TraceInfo.From(options, name), run);
    }

    /// <summary>Runs <paramref name="run"/> as a trace and returns its result.</summary>
    /// <typeparam name="T">What the work returns.</typeparam>
    /// <param name="name">Shown in the list of requests.</param>
    /// <param name="run">The work, given the trace's span.</param>
    public static Task<T> TraceAsync<T>(string name, Func<PulseSpan, Task<T>> run) => TraceAsync(new PulseTraceOptions { Name = name }, run);

    /// <summary>Runs <paramref name="run"/> as a trace described by <paramref name="options"/> and returns its result.</summary>
    /// <typeparam name="T">What the work returns.</typeparam>
    /// <param name="options">The trace's name, user and session references, tags and metadata.</param>
    /// <param name="run">The work, given the trace's span.</param>
    public static Task<T> TraceAsync<T>(PulseTraceOptions options, Func<PulseSpan, Task<T>> run)
    {
        ArgumentNullException.ThrowIfNull(options);
        var name = options.Name ?? "trace";
        return RunAsync(name, options.Kind, TraceInfo.From(options, name), run);
    }

    /// <summary>Runs synchronous work as a trace and returns its result.</summary>
    /// <typeparam name="T">What the work returns.</typeparam>
    /// <param name="options">The trace's name, user and session references, tags and metadata.</param>
    /// <param name="run">The work, given the trace's span.</param>
    public static T Trace<T>(PulseTraceOptions options, Func<PulseSpan, T> run)
    {
        ArgumentNullException.ThrowIfNull(options);
        var name = options.Name ?? "trace";
        return Run(name, options.Kind, TraceInfo.From(options, name), run);
    }

    /// <summary>Runs synchronous work as a trace.</summary>
    /// <param name="options">The trace's name, user and session references, tags and metadata.</param>
    /// <param name="run">The work, given the trace's span.</param>
    public static void Trace(PulseTraceOptions options, Action<PulseSpan> run)
    {
        ArgumentNullException.ThrowIfNull(run);
        Trace(options, span =>
        {
            run(span);
            return true;
        });
    }

    /// <summary>
    /// Starts a trace that ends when you dispose it: <c>using var trace = PulseSdk.StartTrace(...)</c>.
    /// It is current until then, so spans started in the same method belong to it.
    /// Call <see cref="PulseSpan.RecordError(Exception)"/> yourself when the work fails.
    /// </summary>
    /// <param name="options">The trace's name, user and session references, tags and metadata.</param>
    public static PulseSpan StartTrace(PulseTraceOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var name = options.Name ?? "trace";
        return Start(name, options.Kind, TraceInfo.From(options, name));
    }

    /// <summary>
    /// Runs <paramref name="run"/> as one step of the current trace (or starts a trace if
    /// there is none). The span ends when the task completes; an exception marks it failed
    /// and reaches you unchanged.
    /// </summary>
    /// <param name="name">Shown in the waterfall.</param>
    /// <param name="run">The work, given the step's span.</param>
    public static Task SpanAsync(string name, Func<PulseSpan, Task> run) => SpanAsync(name, PulseSpanKind.Chain, run);

    /// <summary>Runs <paramref name="run"/> as one step of the current trace.</summary>
    /// <param name="name">Shown in the waterfall.</param>
    /// <param name="kind">What the step does.</param>
    /// <param name="run">The work, given the step's span.</param>
    public static Task SpanAsync(string name, PulseSpanKind kind, Func<PulseSpan, Task> run) => RunAsync(name, kind, null, run);

    /// <summary>Runs <paramref name="run"/> as one step of the current trace and returns its result.</summary>
    /// <typeparam name="T">What the work returns.</typeparam>
    /// <param name="name">Shown in the waterfall.</param>
    /// <param name="run">The work, given the step's span.</param>
    public static Task<T> SpanAsync<T>(string name, Func<PulseSpan, Task<T>> run) => SpanAsync(name, PulseSpanKind.Chain, run);

    /// <summary>Runs <paramref name="run"/> as one step of the current trace and returns its result.</summary>
    /// <typeparam name="T">What the work returns.</typeparam>
    /// <param name="name">Shown in the waterfall.</param>
    /// <param name="kind">What the step does.</param>
    /// <param name="run">The work, given the step's span.</param>
    public static Task<T> SpanAsync<T>(string name, PulseSpanKind kind, Func<PulseSpan, Task<T>> run) => RunAsync(name, kind, null, run);

    /// <summary>Runs synchronous work as one step of the current trace and returns its result.</summary>
    /// <typeparam name="T">What the work returns.</typeparam>
    /// <param name="name">Shown in the waterfall.</param>
    /// <param name="kind">What the step does.</param>
    /// <param name="run">The work, given the step's span.</param>
    public static T Span<T>(string name, PulseSpanKind kind, Func<PulseSpan, T> run) => Run(name, kind, null, run);

    /// <summary>Runs synchronous work as one step of the current trace.</summary>
    /// <param name="name">Shown in the waterfall.</param>
    /// <param name="kind">What the step does.</param>
    /// <param name="run">The work, given the step's span.</param>
    public static void Span(string name, PulseSpanKind kind, Action<PulseSpan> run)
    {
        ArgumentNullException.ThrowIfNull(run);
        Run(name, kind, null, span =>
        {
            run(span);
            return true;
        });
    }

    /// <summary>
    /// Starts a step that ends when you dispose it: <c>using var span = PulseSdk.StartSpan("search")</c>.
    /// It is current until then. Call <see cref="PulseSpan.RecordError(Exception)"/>
    /// yourself when the work fails.
    /// </summary>
    /// <param name="name">Shown in the waterfall.</param>
    /// <param name="kind">What the step does.</param>
    public static PulseSpan StartSpan(string name, PulseSpanKind kind = PulseSpanKind.Chain) => Start(name, kind, null);

    /// <summary>
    /// Marks the model calls made until you dispose the block, across <c>await</c>, as made
    /// with prompt <paramref name="name"/> at <paramref name="version"/>:
    /// <c>using (PulseSdk.Prompt("answer_ticket", "4")) { ... }</c>. The dashboard then
    /// compares the versions of a prompt by cost, latency, errors and eval pass rates.
    /// </summary>
    /// <remarks>
    /// Both are labels from your code, stored as sent: never put users' data in them, and
    /// do not make the version change on every call. Only <see cref="PulseSpanKind.Llm"/>
    /// spans get them; the innermost block wins. A name that is not 1 to 128 characters of
    /// text, or a version over 64 characters, is left out with a warning instead of throwing.
    /// </remarks>
    /// <param name="name">The template's name, such as <c>answer_ticket</c>.</param>
    /// <param name="version">Its version, such as <c>4</c>, <c>2026-12-18</c> or <c>prod</c>; none when <see langword="null"/>.</param>
    public static IDisposable Prompt(string name, string? version = null) => PromptScope.Enter(PromptRef.Make(name, version));

    /// <summary>As <see cref="Prompt(string, string?)"/>, with a whole-number version, sent as its digits.</summary>
    /// <param name="name">The template's name, such as <c>answer_ticket</c>.</param>
    /// <param name="version">Its version, such as <c>4</c>.</param>
    public static IDisposable Prompt(string name, long version) => PromptScope.Enter(PromptRef.Make(name, version));

    /// <summary>
    /// Tells Pulse what a person thought of an answer, with an optional comment:
    /// <c>PulseSdk.Feedback(traceId, FeedbackRating.Down, "It answered another question.")</c>.
    /// A trace has one feedback, so sending another replaces it, and
    /// <see cref="FeedbackRating.None"/> takes it back.
    /// </summary>
    /// <remarks>
    /// Call this on your server, never with an API key in a page or an app. The comment is
    /// masked by Privacy Shield, cut to 2,000 characters, and left out when content capture
    /// is off. Sending happens in the background, like spans: this returns at once, and a
    /// value Pulse cannot use is a warning in the log, never an exception.
    /// </remarks>
    /// <param name="traceId">
    /// What <see cref="CurrentTraceId"/> was while the answer was made. It can have been to
    /// the user's browser and back; <see langword="null"/> does nothing.
    /// </param>
    /// <param name="rating">Whether the answer helped.</param>
    /// <param name="comment">What the person wrote, if anything.</param>
    public static void Feedback(string? traceId, FeedbackRating rating, string? comment = null) => Active.Feedback(traceId, rating, comment);

    /// <summary>Sends queued spans and feedback now. Returns <see langword="false"/> if <paramref name="timeout"/> expired first.</summary>
    /// <param name="timeout">How long to wait; <see cref="PulseOptions.ShutdownTimeout"/> by default.</param>
    public static Task<bool> FlushAsync(TimeSpan? timeout = null) => Active.FlushAsync(timeout);

    /// <summary>Sends queued spans and stops sending. Call it before ending the process yourself.</summary>
    /// <param name="timeout">How long to wait; <see cref="PulseOptions.ShutdownTimeout"/> by default.</param>
    public static Task ShutdownAsync(TimeSpan? timeout = null) => Active.ShutdownAsync(timeout);

    /// <summary>Makes <paramref name="client"/> the active one and shuts the previous one down in the background.</summary>
    internal static void Replace(PulseClient client)
    {
        var previous = Interlocked.Exchange(ref _active, client);
        _ = ShutdownQuietlyAsync(previous);
    }

    private static PulseSpan Start(string name, PulseSpanKind kind, TraceInfo? trace)
    {
        var (span, attached) = Begin(name, kind, trace, restoresContext: true);
        if (attached)
        {
            Tracer.Current = span; // a synchronous method: the caller keeps this context
        }

        return span;
    }

    private static async Task RunAsync(string name, PulseSpanKind kind, TraceInfo? trace, Func<PulseSpan, Task> run)
    {
        ArgumentNullException.ThrowIfNull(run);
        var (span, attached) = Begin(name, kind, trace, restoresContext: false);
        if (attached)
        {
            Tracer.Current = span; // an async method: the caller's context comes back when it returns
        }

        try
        {
            await run(span).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            End(span, error);
            throw;
        }

        End(span, null);
    }

    private static async Task<T> RunAsync<T>(string name, PulseSpanKind kind, TraceInfo? trace, Func<PulseSpan, Task<T>> run)
    {
        ArgumentNullException.ThrowIfNull(run);
        var (span, attached) = Begin(name, kind, trace, restoresContext: false);
        if (attached)
        {
            Tracer.Current = span;
        }

        T result;
        try
        {
            result = await run(span).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            End(span, error);
            throw;
        }

        End(span, null);
        return result;
    }

    private static T Run<T>(string name, PulseSpanKind kind, TraceInfo? trace, Func<PulseSpan, T> run)
    {
        ArgumentNullException.ThrowIfNull(run);
        var (span, attached) = Begin(name, kind, trace, restoresContext: false);
        var previous = Tracer.Current;
        if (attached)
        {
            Tracer.Current = span;
        }

        T result;
        try
        {
            result = run(span);
        }
        catch (Exception error)
        {
            End(span, error);
            throw;
        }
        finally
        {
            if (attached)
            {
                Tracer.Current = previous;
            }
        }

        if (result is Task task)
        {
            // Asynchronous work passed to the synchronous overload: the span ends with the task.
            _ = task.ContinueWith(
                static (done, state) => End((PulseSpan)state!, done.Exception?.InnerException ?? (done.IsCanceled ? new TaskCanceledException() : null)),
                span,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
        else
        {
            End(span, null);
        }

        return result;
    }

    private static (PulseSpan Span, bool Attached) Begin(string name, PulseSpanKind kind, TraceInfo? trace, bool restoresContext)
    {
        if (!Enum.IsDefined(kind))
        {
            throw new ArgumentOutOfRangeException(nameof(kind), kind, "Choose a kind from PulseSpanKind.");
        }

        try
        {
            return (Active.Tracer.Start(name ?? "span", kind, trace, restoresContext), true);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Log.Warn($"could not start span \"{name}\"", error);
            return (PulseSpan.Detached(name ?? "span", kind), false);
        }
    }

    private static void End(PulseSpan span, Exception? error)
    {
        try
        {
            if (error is not null)
            {
                span.RecordError(error);
            }

            span.Finish();
        }
        catch (Exception failure) when (failure is not OutOfMemoryException)
        {
            Log.Warn($"could not finish span \"{span.Name}\"", failure);
        }
    }

    private static async Task ShutdownQuietlyAsync(PulseClient client)
    {
        try
        {
            await client.ShutdownAsync().ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Log.Debug($"could not shut down the previous configuration ({Log.Describe(error)})");
        }
    }

    private static void OnProcessExit(object? sender, EventArgs e)
    {
        try
        {
            var client = Active;
            client.ShutdownAsync().Wait(client.Config.ShutdownTimeout + TimeSpan.FromSeconds(1));
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Log.Debug($"could not send queued spans at exit ({Log.Describe(error)})");
        }
    }

    private static string ReadVersion()
    {
        var version = typeof(PulseSdk).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";
        var plus = version.IndexOf('+', StringComparison.Ordinal);
        return plus < 0 ? version : version[..plus];
    }
}
