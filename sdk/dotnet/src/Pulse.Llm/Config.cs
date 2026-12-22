using System.Globalization;

namespace Pulse.Llm;

/// <summary>A resolved configuration: options win over <c>PULSE_*</c> variables, which win over defaults.</summary>
internal sealed record Config
{
    public const string DefaultEndpoint = "http://localhost:8080";

    // What a terminal wraps pasted text in when bracketed paste is on: invisible on
    // screen, but no HTTP server accepts a header that contains them.
    private static readonly string[] PasteMarkers = ["\u001b[200~", "\u001b[201~"];
    private static readonly string[] TrueWords = ["1", "true", "yes", "on"];

    public string? ApiKey { get; init; }
    public string Endpoint { get; init; } = DefaultEndpoint;
    public bool Enabled { get; init; } = true;
    public double SampleRate { get; init; } = 1;
    public bool CaptureContent { get; init; } = true;
    public bool Privacy { get; init; } = true;
    public PrivacyShieldOptions? PrivacyShield { get; init; }
    public string? PrivacyKey { get; init; }
    public bool Guard { get; init; } = true;
    public GuardFailureMode GuardOnError { get; init; } = GuardFailureMode.Open;
    public TimeSpan FlushInterval { get; init; } = TimeSpan.FromSeconds(2);
    public int MaxBatchSpans { get; init; } = 100;
    public int MaxQueueSpans { get; init; } = 10_000;
    public int MaxRetries { get; init; } = 5;
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan ShutdownTimeout { get; init; } = TimeSpan.FromSeconds(5);
    public HttpMessageHandler? HttpHandler { get; init; }

    /// <summary>A configuration that records nothing and sends nothing.</summary>
    public static Config Disabled { get; } = new() { Enabled = false };

    /// <summary>The API key, when it would be sent: the SDK is on and the key fits in a header.</summary>
    public string? SendableApiKey => Enabled && ApiKey is not null && IsSendableApiKey(ApiKey) ? ApiKey : null;

    /// <summary>Full URL of the ingest endpoint.</summary>
    public Uri SpansUrl => new($"{Endpoint.TrimEnd('/')}/v1/spans");

    /// <summary>Full URL of the user feedback endpoint.</summary>
    public Uri FeedbackUrl => new($"{Endpoint.TrimEnd('/')}/v1/feedback");

    /// <summary>Full URL of the Budget Guard state.</summary>
    public Uri GuardUrl => new($"{Endpoint.TrimEnd('/')}/v1/guard");

    /// <summary>
    /// Builds a configuration from <paramref name="options"/> and the environment
    /// (<paramref name="environment"/> reads a variable; the process's by default).
    /// Throws an <see cref="ArgumentException"/> for values that cannot work.
    /// </summary>
    public static Config Resolve(PulseOptions? options, Func<string, string?>? environment = null)
    {
        options ??= new PulseOptions();
        var env = environment ?? Environment.GetEnvironmentVariable;
        var config = new Config
        {
            ApiKey = CleanApiKey(options.ApiKey ?? env("PULSE_API_KEY")),
            Endpoint = options.Endpoint ?? Blank(env("PULSE_ENDPOINT")) ?? DefaultEndpoint,
            Enabled = options.Enabled ?? Bool(env("PULSE_ENABLED")) ?? true,
            SampleRate = options.SampleRate ?? Number(env("PULSE_SAMPLE_RATE")) ?? 1,
            CaptureContent = options.CaptureContent ?? Bool(env("PULSE_CAPTURE_CONTENT")) ?? true,
            Privacy = options.Privacy ?? Bool(env("PULSE_PRIVACY")) ?? true,
            PrivacyShield = options.PrivacyShield,
            // Not trimmed, as in the other SDKs: the same key must give the same placeholders.
            PrivacyKey = options.PrivacyKey ?? NullIfEmpty(env("PULSE_PRIVACY_KEY")),
            Guard = options.Guard ?? Bool(env("PULSE_GUARD")) ?? true,
            GuardOnError = options.GuardOnError ?? FailureMode(env("PULSE_GUARD_ON_ERROR")) ?? GuardFailureMode.Open,
            FlushInterval = options.FlushInterval,
            MaxBatchSpans = options.MaxBatchSpans,
            MaxQueueSpans = options.MaxQueueSpans,
            MaxRetries = options.MaxRetries,
            RequestTimeout = options.RequestTimeout,
            ShutdownTimeout = options.ShutdownTimeout,
            HttpHandler = options.HttpHandler,
        };
        config.Check();
        return config;
    }

    /// <summary>
    /// Removes what copying and pasting leaves around a key: whitespace and line
    /// breaks, a byte order mark, and a terminal's bracketed-paste markers.
    /// </summary>
    public static string? CleanApiKey(string? value)
    {
        if (value is null)
        {
            return null;
        }

        var cleaned = value;
        foreach (var marker in PasteMarkers)
        {
            cleaned = cleaned.Replace(marker, "", StringComparison.Ordinal);
        }

        cleaned = cleaned.Trim().Trim('﻿').Trim();
        return cleaned.Length == 0 ? null : cleaned;
    }

    /// <summary>True if the key fits in an HTTP header: printable ASCII, without spaces.</summary>
    public static bool IsSendableApiKey(string value) =>
        value.Length > 0 && !value.AsSpan().ContainsAnyExceptInRange('!', '~');

    private void Check()
    {
        if (!Uri.TryCreate(Endpoint, UriKind.Absolute, out var endpoint) || (endpoint.Scheme != Uri.UriSchemeHttp && endpoint.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException("The endpoint must be an http:// or https:// URL.", "options");
        }

        if (!(SampleRate >= 0 && SampleRate <= 1))
        {
            throw new ArgumentOutOfRangeException("options", SampleRate, "The sample rate must be between 0 and 1.");
        }

        if (FlushInterval <= TimeSpan.Zero || RequestTimeout <= TimeSpan.Zero || ShutdownTimeout < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException("options", "Intervals and timeouts must be positive.");
        }

        if (MaxBatchSpans is < 1 or > 500)
        {
            throw new ArgumentOutOfRangeException("options", MaxBatchSpans, "MaxBatchSpans must be from 1 to 500 (the ingest limit).");
        }

        if (MaxQueueSpans < MaxBatchSpans)
        {
            throw new ArgumentOutOfRangeException("options", MaxQueueSpans, "MaxQueueSpans must be at least MaxBatchSpans.");
        }

        if (MaxRetries < 0)
        {
            throw new ArgumentOutOfRangeException("options", MaxRetries, "MaxRetries must be 0 or more.");
        }

        if (!Enum.IsDefined(GuardOnError))
        {
            throw new ArgumentOutOfRangeException("options", GuardOnError, "GuardOnError must be Open or Closed.");
        }

        if (PrivacyShield is not null)
        {
            Pulse.Llm.PrivacyShield.Check(PrivacyShield);
        }
    }

    /// <summary><c>open</c> or <c>closed</c>, in any case; anything else cannot work.</summary>
    private static GuardFailureMode? FailureMode(string? value) => Blank(value)?.ToLowerInvariant() switch
    {
        null => null,
        "open" => GuardFailureMode.Open,
        "closed" => GuardFailureMode.Closed,
        _ => throw new ArgumentException("PULSE_GUARD_ON_ERROR must be \"open\" or \"closed\"."),
    };

    private static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static bool? Bool(string? value) =>
        value is null ? null : TrueWords.Contains(value.Trim().ToLowerInvariant(), StringComparer.Ordinal);

    private static double? Number(string? value)
    {
        var text = Blank(value);
        if (text is null)
        {
            return null;
        }

        // A value that is not a number is NaN, which the range check refuses.
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? number : double.NaN;
    }
}
