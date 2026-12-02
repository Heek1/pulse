using System.ComponentModel.DataAnnotations;

namespace Pulse.Api.Ingest;

/// <summary>Ingest limits (<c>Pulse:Ingest</c>). Defaults suit a small team's traffic.</summary>
public sealed class IngestOptions
{
    public const string Section = "Pulse:Ingest";

    /// <summary>Sustained requests per second per API key.</summary>
    [Range(0.01, 100_000)]
    public double KeyRequestsPerSecond { get; set; } = 50;

    /// <summary>Burst size per API key.</summary>
    [Range(1, 100_000)]
    public int KeyBurst { get; set; } = 100;

    /// <summary>Sustained requests per second per client IP.</summary>
    [Range(0.01, 100_000)]
    public double IpRequestsPerSecond { get; set; } = 100;

    /// <summary>Burst size per client IP.</summary>
    [Range(1, 100_000)]
    public int IpBurst { get; set; } = 200;

    /// <summary>Failed authentications per minute per client IP before further attempts are refused unverified.</summary>
    [Range(1, 10_000)]
    public int AuthFailuresPerMinute { get; set; } = 10;

    /// <summary>Stream entries waiting for workers before ingest answers <c>429</c>.</summary>
    [Range(1, 10_000_000)]
    public long MaxBacklog { get; set; } = 10_000;

    /// <summary><c>Retry-After</c> sent under backpressure.</summary>
    [Range(1, 300)]
    public int BackpressureRetryAfterSeconds { get; set; } = 5;
}
