namespace Pulse.Llm;

/// <summary>One configured connection to Pulse: the exporter, Privacy Shield, Budget Guard and the tracer.</summary>
internal sealed class PulseClient
{
    // A guard request that takes longer is given up; the next refresh tries again.
    private static readonly TimeSpan GuardTimeout = TimeSpan.FromSeconds(5);
    private readonly PrivacyShield? _privacy;

    public PulseClient(Config config, TimeProvider? time = null)
    {
        Config = config;
        var clock = time ?? TimeProvider.System;
        // A key a server would refuse in a header is not sent at all; Init says why.
        var apiKey = config.SendableApiKey;
        Exporter = apiKey is null
            ? null
            : new BatchExporter(
                new ExporterOptions(
                    config.SpansUrl,
                    config.FeedbackUrl,
                    apiKey,
                    config.FlushInterval,
                    config.MaxBatchSpans,
                    config.MaxQueueSpans,
                    config.MaxRetries,
                    config.RequestTimeout,
                    config.ShutdownTimeout),
                config.HttpHandler,
                clock);
        // Masking only matters for what is sent, so there is no masker when nothing is.
        _privacy = config.Privacy && Exporter is not null ? new PrivacyShield(config.PrivacyShield, config.PrivacyKey, apiKey) : null;
        Tracer = new Tracer(Exporter, new TracerOptions(config.SampleRate, config.CaptureContent, _privacy, clock));
        Guard = apiKey is null || !config.Guard
            ? null
            : new Guard(
                new GuardOptions(config.GuardUrl, apiKey, config.GuardOnError, config.RequestTimeout < GuardTimeout ? config.RequestTimeout : GuardTimeout),
                config.HttpHandler,
                clock);
        Guard?.Start();
    }

    public Config Config { get; }
    public BatchExporter? Exporter { get; }
    public Tracer Tracer { get; }

    /// <summary>Budget Guard, when Pulse is configured to send and the guard is on.</summary>
    public Guard? Guard { get; }

    /// <summary>Queues what a person thought of a trace's answer; see <see cref="PulseSdk.Feedback"/>.</summary>
    public void Feedback(string? traceId, FeedbackRating rating, string? comment)
    {
        if (Exporter is null)
        {
            return;
        }

        try
        {
            if (WireFeedback.Make(traceId, rating, comment, _privacy, Config.CaptureContent) is { } feedback)
            {
                Exporter.EnqueueFeedback(feedback);
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Log.Warn("could not send feedback", error);
        }
    }

    /// <summary>Sends queued spans and feedback now; <see langword="false"/> if the timeout expired first.</summary>
    public Task<bool> FlushAsync(TimeSpan? timeout = null) => Exporter is null ? Task.FromResult(true) : Exporter.FlushAsync(timeout);

    /// <summary>Flushes and stops sending, and stops the guard's refresh.</summary>
    public Task ShutdownAsync(TimeSpan? timeout = null)
    {
        Guard?.Dispose();
        return Exporter is null ? Task.CompletedTask : Exporter.ShutdownAsync(timeout);
    }
}
