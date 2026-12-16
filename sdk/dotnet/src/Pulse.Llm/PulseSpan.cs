using System.Text.Json.Nodes;

namespace Pulse.Llm;

/// <summary>
/// One step of a trace. Get one from <see cref="PulseSdk.SpanAsync(string, Func{PulseSpan, Task})"/>,
/// <see cref="PulseSdk.TraceAsync(string, Func{PulseSpan, Task})"/> or
/// <see cref="PulseSdk.StartSpan(string, PulseSpanKind)"/>; it cannot be constructed.
/// Every method is safe to call from several threads, and none of them throws
/// because of Pulse.
/// </summary>
public sealed class PulseSpan : IDisposable
{
    private const int MaxErrorMessage = 4096;
    private static readonly TimeSpan MaxDuration = TimeSpan.FromHours(24);

    private readonly Lock _sync = new();
    private readonly Tracer? _tracer;
    private readonly IMasker? _privacy;
    private readonly PulseSpan? _parent;
    private readonly bool _restoresContext;
    private int _finished;

    internal PulseSpan(
        Tracer? tracer,
        string traceId,
        string spanId,
        PulseSpan? parent,
        PulseSpanKind kind,
        string name,
        DateTimeOffset startedAt,
        bool sampled,
        bool captureContent,
        TraceInfo? trace,
        IMasker? privacy,
        bool restoresContext)
    {
        _tracer = tracer;
        TraceId = traceId;
        SpanId = spanId;
        _parent = parent;
        ParentSpanId = parent?.SpanId;
        Kind = kind;
        Name = name;
        StartedAt = startedAt;
        Sampled = sampled;
        CaptureContent = captureContent;
        Trace = trace;
        _privacy = privacy;
        _restoresContext = restoresContext;
    }

    /// <summary>The trace's id: 32 lowercase hex characters.</summary>
    public string TraceId { get; }

    /// <summary>This span's id: 16 lowercase hex characters.</summary>
    public string SpanId { get; }

    /// <summary>The id of the span this one runs inside; <see langword="null"/> for a trace's first span.</summary>
    public string? ParentSpanId { get; }

    /// <summary>What the step does.</summary>
    public PulseSpanKind Kind { get; }

    /// <summary>Shown in the waterfall; up to 256 characters are sent.</summary>
    public string Name { get; set; }

    /// <summary>Whether the span will be sent: Pulse is configured and the trace was sampled.</summary>
    public bool IsRecording => Sampled && _tracer is { Recording: true };

    internal DateTimeOffset StartedAt { get; }
    internal DateTimeOffset? EndedAt { get; private set; }

    /// <summary>Whether the trace was sampled; unsampled spans are timed but never sent.</summary>
    internal bool Sampled { get; }

    /// <summary>Whether <see cref="SetInput"/> and <see cref="SetOutput"/> copy content; false when it would go nowhere.</summary>
    internal bool CaptureContent { get; }

    internal TraceInfo? Trace { get; private set; }
    internal bool Failed { get; private set; }
    internal string? ErrorMessage { get; private set; }
    internal string? Provider { get; set; }
    internal string? Model { get; set; }
    internal long? InputTokens { get; set; }
    internal long? OutputTokens { get; set; }
    internal JsonNode? Input { get; private set; }
    internal JsonNode? Output { get; private set; }

    /// <summary>Attributes in the order they were first set; Privacy Shield's counts are kept here too.</summary>
    internal OrderedDictionary<string, object?> Attributes { get; } = new(StringComparer.Ordinal);

    /// <summary>Attaches text; it is masked by Privacy Shield like captured content.</summary>
    /// <param name="key">The attribute's name, such as <c>retries</c>.</param>
    /// <param name="value">Up to 1,024 characters are sent.</param>
    public void SetAttribute(string key, string? value)
    {
        lock (_sync)
        {
            Attributes[key] = value is not null && _privacy is not null ? _privacy.Mask(value, Attributes) : value;
        }
    }

    /// <summary>Attaches a flag.</summary>
    /// <param name="key">The attribute's name.</param>
    /// <param name="value">The value.</param>
    public void SetAttribute(string key, bool value) => Set(key, value);

    /// <summary>Attaches a whole number.</summary>
    /// <param name="key">The attribute's name.</param>
    /// <param name="value">The value.</param>
    public void SetAttribute(string key, long value) => Set(key, value);

    /// <summary>Attaches a number.</summary>
    /// <param name="key">The attribute's name.</param>
    /// <param name="value">The value.</param>
    public void SetAttribute(string key, double value) => Set(key, value);

    /// <summary>Marks the span as a call to <paramref name="model"/> at <paramref name="provider"/>; used for pricing.</summary>
    /// <param name="provider">Such as <c>openai</c>, <c>anthropic</c> or <c>mistral</c>.</param>
    /// <param name="model">The model id the provider prices, such as <c>gpt-5-mini</c>.</param>
    public void SetModel(string provider, string model)
    {
        lock (_sync)
        {
            Provider = provider?.ToLowerInvariant();
            Model = model;
        }
    }

    /// <summary>Records the token counts the provider reported.</summary>
    /// <param name="inputTokens">The whole prompt, cached tokens included.</param>
    /// <param name="outputTokens">The answer, reasoning tokens included.</param>
    public void SetUsage(long? inputTokens, long? outputTokens)
    {
        lock (_sync)
        {
            InputTokens = inputTokens;
            OutputTokens = outputTokens;
        }
    }

    /// <summary>
    /// Records the prompt or arguments, unless content capture is off. A copy is taken
    /// now, so later changes to <paramref name="value"/> are not recorded; above 32 KiB
    /// only a preview is kept.
    /// </summary>
    /// <param name="value">Text, a <see cref="JsonNode"/>, or an object copied through its public properties.</param>
    public void SetInput(object? value)
    {
        if (CaptureContent)
        {
            var copy = Capture(value);
            lock (_sync)
            {
                Input = Wire.Content(copy, _privacy, Attributes);
            }
        }
    }

    /// <summary>Records the completion or result, unless content capture is off (copied like <see cref="SetInput"/>).</summary>
    /// <param name="value">Text, a <see cref="JsonNode"/>, or an object copied through its public properties.</param>
    public void SetOutput(object? value)
    {
        if (CaptureContent)
        {
            var copy = Capture(value);
            lock (_sync)
            {
                Output = Wire.Content(copy, _privacy, Attributes);
            }
        }
    }

    /// <summary>Marks the span as failed. The message is masked: errors often quote the input.</summary>
    /// <param name="error">Recorded as "Type: message".</param>
    public void RecordError(Exception error) => RecordError(error is null ? "error" : Log.Describe(error));

    /// <summary>Marks the span as failed with a message of your own.</summary>
    /// <param name="message">Up to 4,096 characters are sent.</param>
    public void RecordError(string message)
    {
        lock (_sync)
        {
            Failed = true;
            var text = message ?? "error";
            if (_privacy is not null)
            {
                text = _privacy.Mask(text, Attributes);
            }

            ErrorMessage = Wire.Cut(text, MaxErrorMessage);
        }
    }

    /// <summary>
    /// Ends the span and queues it to be sent. For a span from
    /// <see cref="PulseSdk.StartSpan(string, PulseSpanKind)"/>, the span it ran inside
    /// becomes current again. Only the first call counts.
    /// </summary>
    public void Dispose()
    {
        if (_restoresContext && ReferenceEquals(Tracer.Current, this))
        {
            Tracer.Current = _parent;
        }

        Finish();
    }

    /// <summary>Stamps the end time and hands the span to its tracer, once.</summary>
    internal void Finish()
    {
        if (Interlocked.Exchange(ref _finished, 1) == 1)
        {
            return;
        }

        try
        {
            _tracer?.Finish(this);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Log.Warn($"could not finish span \"{Name}\"", error);
        }
    }

    /// <summary>Stamps the end time (only the first call counts).</summary>
    internal void End(DateTimeOffset now)
    {
        lock (_sync)
        {
            EndedAt ??= now;
        }
    }

    /// <summary>Masks the trace-level fields a root span carries (user and session references, tags, metadata).</summary>
    internal void MaskTrace()
    {
        if (Trace is null || _privacy is null)
        {
            return;
        }

        lock (_sync)
        {
            var info = Trace;
            Trace = new TraceInfo
            {
                Name = info.Name,
                UserRef = string.IsNullOrEmpty(info.UserRef) ? info.UserRef : _privacy.Mask(info.UserRef, Attributes),
                SessionRef = string.IsNullOrEmpty(info.SessionRef) ? info.SessionRef : _privacy.Mask(info.SessionRef, Attributes),
                Tags = [.. info.Tags.Select(tag => _privacy.Mask(tag, Attributes))],
                Metadata = _privacy.MaskTree(info.Metadata, Attributes) as JsonObject,
            };
        }
    }

    /// <summary>
    /// The span as the ingest API expects it. Values the API would reject are cleaned or
    /// dropped here, because one invalid span makes the API reject its whole batch.
    /// </summary>
    internal WireSpan ToWire(DateTimeOffset now)
    {
        lock (_sync)
        {
            var ended = EndedAt ?? now;
            if (ended < StartedAt)
            {
                ended = StartedAt;
            }
            else if (ended - StartedAt > MaxDuration)
            {
                ended = StartedAt + MaxDuration;
            }

            WireTrace? trace = null;
            if (Trace is not null)
            {
                trace = new WireTrace
                {
                    Name = Wire.Text(Trace.Name, 256),
                    UserRef = Wire.Text(Trace.UserRef, 256),
                    SessionRef = Wire.Text(Trace.SessionRef, 256),
                    Tags = Wire.Tags(Trace.Tags),
                    Metadata = Trace.Metadata is null
                        ? null
                        : Wire.Metadata(Trace.Metadata.Select(pair => new KeyValuePair<string, object?>(pair.Key, pair.Value))),
                };
            }

            return new WireSpan
            {
                TraceId = TraceId,
                SpanId = SpanId,
                ParentSpanId = ParentSpanId,
                Kind = KindName(Kind),
                Name = Wire.Text(Name, 256) ?? "span",
                StartedAt = StartedAt,
                EndedAt = ended,
                Status = Failed ? "error" : "ok",
                ErrorMessage = ErrorMessage,
                Provider = Wire.Token(Provider, 64),
                Model = Wire.Token(Model, 128),
                InputTokens = Wire.TokenCount(InputTokens),
                OutputTokens = Wire.TokenCount(OutputTokens),
                Input = Input?.DeepClone(),
                Output = Output?.DeepClone(),
                Attributes = Wire.Attributes(Attributes),
                Trace = trace,
            };
        }
    }

    /// <summary>The kind's name on the wire.</summary>
    internal static string KindName(PulseSpanKind kind) => kind switch
    {
        PulseSpanKind.Llm => "llm",
        PulseSpanKind.Tool => "tool",
        PulseSpanKind.Retrieval => "retrieval",
        PulseSpanKind.Agent => "agent",
        _ => "chain",
    };

    /// <summary>A span that records into nothing, used when the SDK itself failed.</summary>
    internal static PulseSpan Detached(string name, PulseSpanKind kind) =>
        new(null, new string('0', 32), new string('0', 16), null, kind, name, DateTimeOffset.UtcNow, false, false, null, null, false);

    private void Set(string key, object value)
    {
        lock (_sync)
        {
            Attributes[key] = value;
        }
    }

    private static JsonNode? Capture(object? value)
    {
        try
        {
            return Wire.ToJson(value);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Log.Debug($"could not capture content ({Log.Describe(error)})");
            return null;
        }
    }
}
