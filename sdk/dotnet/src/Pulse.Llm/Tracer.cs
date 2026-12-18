namespace Pulse.Llm;

/// <summary>Receives finished spans.</summary>
internal interface ISpanSink
{
    void Enqueue(WireSpan span);
}

/// <summary>What a tracer needs besides its sink.</summary>
internal sealed record TracerOptions(double SampleRate, bool CaptureContent, IMasker? Privacy, TimeProvider Time);

/// <summary>Creates spans, keeps the current one in context, and hands finished spans to the exporter.</summary>
internal sealed class Tracer(ISpanSink? sink, TracerOptions options)
{
    // The API accepts spans that started within the last 7 days; an hour of margin covers clock skew.
    private static readonly TimeSpan MaxAge = TimeSpan.FromHours((7 * 24) - 1);
    private static readonly AsyncLocal<PulseSpan?> Active = new();

    /// <summary>The span of the code that is running, across <c>await</c>.</summary>
    public static PulseSpan? Current
    {
        get => Active.Value;
        set => Active.Value = value;
    }

    /// <summary>Whether finished spans go anywhere; integrations skip capture work when they do not.</summary>
    public bool Recording => sink is not null;

    public TimeProvider Time => options.Time;

    /// <summary>
    /// Starts a span inside the current one, or a new trace. With
    /// <paramref name="restoresContext"/>, disposing the span makes its parent current again.
    /// </summary>
    public PulseSpan Start(string name, PulseSpanKind kind, TraceInfo? trace, bool restoresContext = false)
    {
        var parent = Current;
        string traceId;
        bool sampled;
        var info = trace;
        if (parent is null)
        {
            traceId = Ids.NewTraceId();
            // Sampling is decided once per trace, so a trace is always complete or absent.
            sampled = options.SampleRate >= 1 || Random.Shared.NextDouble() < options.SampleRate;
        }
        else
        {
            traceId = parent.TraceId;
            sampled = parent.Sampled;
            info = null; // trace-level fields belong to the root span only
        }

        var span = new PulseSpan(
            this,
            traceId,
            Ids.NewSpanId(),
            parent,
            kind,
            name,
            options.Time.GetUtcNow(),
            sampled,
            // Content is only captured (copied and masked) when the span will be sent.
            options.CaptureContent && sampled && sink is not null,
            info,
            // Unsampled spans are never sent, so their text is never masked.
            sampled ? options.Privacy : null,
            restoresContext);
        // Only model calls say which prompt they ran with, so a trace shows which call used it.
        if (kind == PulseSpanKind.Llm && PromptScope.Current is { } prompt)
        {
            span.Attributes[PromptRef.NameAttribute] = prompt.Name;
            if (prompt.Version is not null)
            {
                span.Attributes[PromptRef.VersionAttribute] = prompt.Version;
            }
        }

        if (span.Sampled && sink is not null)
        {
            span.MaskTrace();
        }

        return span;
    }

    public void Finish(PulseSpan span)
    {
        var now = options.Time.GetUtcNow();
        span.End(now);
        if (!span.Sampled || sink is null)
        {
            return;
        }

        if (now - span.StartedAt > MaxAge)
        {
            Log.Warn($"span \"{span.Name}\" started more than 7 days ago; the API would reject it");
            return;
        }

        sink.Enqueue(span.ToWire(now));
    }
}
