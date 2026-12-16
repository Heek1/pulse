namespace Pulse.Llm;

/// <summary>
/// How Pulse is configured. A property left unset falls back to its <c>PULSE_*</c>
/// environment variable, then to the default.
/// </summary>
public sealed class PulseOptions
{
    /// <summary>A project API key (<c>pk_…</c>); defaults to <c>PULSE_API_KEY</c>. Without one nothing is sent.</summary>
    public string? ApiKey { get; set; }

    /// <summary>Where Pulse runs; defaults to <c>PULSE_ENDPOINT</c> or http://localhost:8080.</summary>
    public string? Endpoint { get; set; }

    /// <summary><see langword="false"/> turns the SDK into a no-op (<c>PULSE_ENABLED</c>).</summary>
    public bool? Enabled { get; set; }

    /// <summary>The share of traces to send, from 0 to 1 (<c>PULSE_SAMPLE_RATE</c>).</summary>
    public double? SampleRate { get; set; }

    /// <summary>
    /// <see langword="false"/> sends no prompts or outputs, only timings, tokens and costs
    /// (<c>PULSE_CAPTURE_CONTENT</c>).
    /// </summary>
    public bool? CaptureContent { get; set; }

    /// <summary>
    /// Privacy Shield masks personal data and secrets in everything recorded before it
    /// is sent (<c>PULSE_PRIVACY</c>); on unless set to <see langword="false"/>.
    /// </summary>
    public bool? Privacy { get; set; }

    /// <summary>What Privacy Shield masks: every built-in detector by default.</summary>
    public PrivacyShieldOptions? PrivacyShield { get; set; }

    /// <summary>
    /// The key for Privacy Shield's placeholders (<c>PULSE_PRIVACY_KEY</c>). Set it to keep
    /// placeholders stable when the API key is rotated; by default it is derived from the
    /// API key, which Pulse itself never stores.
    /// </summary>
    public string? PrivacyKey { get; set; }

    /// <summary>
    /// Budget Guard applies the project's budget policy to model calls made through
    /// <see cref="PulseHandler"/> (<c>PULSE_GUARD</c>); on unless set to <see langword="false"/>.
    /// </summary>
    public bool? Guard { get; set; }

    /// <summary>What Budget Guard does while Pulse cannot be reached (<c>PULSE_GUARD_ON_ERROR</c>); <see cref="GuardFailureMode.Open"/> by default.</summary>
    public GuardFailureMode? GuardOnError { get; set; }

    /// <summary>How often queued spans are sent; 2 seconds by default.</summary>
    public TimeSpan FlushInterval { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>Spans per request, from 1 to 500 (the ingest limit); 100 by default.</summary>
    public int MaxBatchSpans { get; set; } = 100;

    /// <summary>Spans kept while Pulse cannot be reached; the oldest are dropped beyond this. 10,000 by default.</summary>
    public int MaxQueueSpans { get; set; } = 10_000;

    /// <summary>How often a failed request is retried; 5 by default.</summary>
    public int MaxRetries { get; set; } = 5;

    /// <summary>How long one request to Pulse may take; 10 seconds by default.</summary>
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>How long <see cref="PulseSdk.ShutdownAsync"/> and the exit hook wait for queued spans; 5 seconds by default.</summary>
    public TimeSpan ShutdownTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Receives the SDK's warnings; standard error by default.</summary>
    public IPulseLogger? Logger { get; set; }

    /// <summary>Sends the SDK's own requests to Pulse, such as through a proxy; a new handler by default. It is not disposed.</summary>
    public HttpMessageHandler? HttpHandler { get; set; }
}
