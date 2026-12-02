namespace Pulse.Core.Ingest;

/// <summary>
/// Hard limits of the ingest contract. They protect the API, the stream and the
/// database from oversized or hostile input; SDKs batch below them.
/// </summary>
public static class IngestLimits
{
    /// <summary>Request body size, both as sent and after gzip decompression.</summary>
    public const int MaxBodyBytes = 1024 * 1024;

    /// <summary>Spans per request.</summary>
    public const int MaxSpans = 500;

    /// <summary>JSON nesting depth of a request.</summary>
    public const int MaxJsonDepth = 32;

    public const int MaxNameLength = 256;
    public const int MaxErrorMessageLength = 4096;
    public const int MaxProviderLength = 64;
    public const int MaxModelLength = 128;
    public const int MaxRefLength = 256;
    public const int MaxTags = 20;
    public const int MaxTagLength = 64;
    public const int MaxTokens = 10_000_000;

    /// <summary><c>input</c> and <c>output</c> larger than this are truncated, not rejected.</summary>
    public const int MaxContentBytes = 32 * 1024;

    /// <summary>Characters of a truncated payload kept as a preview.</summary>
    public const int TruncatedPreviewLength = 4 * 1024;

    public const int MaxAttributes = 64;
    public const int MaxAttributesBytes = 16 * 1024;
    public const int MaxMetadataBytes = 8 * 1024;

    /// <summary>Validation errors reported per request; the rest are summarised.</summary>
    public const int MaxReportedErrors = 50;

    /// <summary>Longest accepted span.</summary>
    public static readonly TimeSpan MaxDuration = TimeSpan.FromHours(24);

    /// <summary>Oldest accepted span start, relative to receipt (SDKs that were offline).</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromDays(7);

    /// <summary>Tolerated clock skew of the sending application.</summary>
    public static readonly TimeSpan MaxClockSkew = TimeSpan.FromMinutes(5);
}
