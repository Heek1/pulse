namespace Pulse.Llm;

/// <summary>One configured connection to Pulse: the exporter and the tracer.</summary>
internal sealed class PulseClient
{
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
                    apiKey,
                    config.FlushInterval,
                    config.MaxBatchSpans,
                    config.MaxQueueSpans,
                    config.MaxRetries,
                    config.RequestTimeout,
                    config.ShutdownTimeout),
                config.HttpHandler,
                clock);
        Tracer = new Tracer(Exporter, new TracerOptions(config.SampleRate, config.CaptureContent, Privacy: null, clock));
    }

    public Config Config { get; }
    public BatchExporter? Exporter { get; }
    public Tracer Tracer { get; }

    /// <summary>Sends queued spans now; <see langword="false"/> if the timeout expired first.</summary>
    public Task<bool> FlushAsync(TimeSpan? timeout = null) => Exporter is null ? Task.FromResult(true) : Exporter.FlushAsync(timeout);

    /// <summary>Flushes and stops sending.</summary>
    public Task ShutdownAsync(TimeSpan? timeout = null) => Exporter is null ? Task.CompletedTask : Exporter.ShutdownAsync(timeout);
}
