using System.Text.Json;

namespace Pulse.Core.Ingest;

/// <summary>Body of <c>POST /v1/spans</c>. Every field is optional here so the
/// validator can report all problems at once with precise paths.</summary>
public sealed record SpanBatchRequest
{
    public IReadOnlyList<SpanRequest?>? Spans { get; init; }
}

/// <summary>One finished span as an SDK sends it.</summary>
public sealed record SpanRequest
{
    public string? TraceId { get; init; }

    public string? SpanId { get; init; }

    public string? ParentSpanId { get; init; }

    public string? Kind { get; init; }

    public string? Name { get; init; }

    public DateTimeOffset? StartedAt { get; init; }

    public DateTimeOffset? EndedAt { get; init; }

    public string? Status { get; init; }

    public string? ErrorMessage { get; init; }

    public string? Provider { get; init; }

    public string? Model { get; init; }

    public long? InputTokens { get; init; }

    public long? OutputTokens { get; init; }

    public JsonElement? Input { get; init; }

    public JsonElement? Output { get; init; }

    public JsonElement? Attributes { get; init; }

    /// <summary>Trace-level fields; usually sent with the root span.</summary>
    public TraceRequest? Trace { get; init; }
}

/// <summary>Fields that describe the whole trace rather than one span.</summary>
public sealed record TraceRequest
{
    public string? Name { get; init; }

    public string? UserRef { get; init; }

    public string? SessionRef { get; init; }

    public IReadOnlyList<string?>? Tags { get; init; }

    public JsonElement? Metadata { get; init; }
}

/// <summary>A validated, normalised span, as carried on the ingest stream.</summary>
public sealed record IngestSpan(
    Guid TraceId,
    long SpanId,
    long? ParentSpanId,
    SpanKind Kind,
    string Name,
    DateTimeOffset StartedAt,
    DateTimeOffset EndedAt,
    SpanStatus Status,
    string? ErrorMessage,
    string? Provider,
    string? Model,
    int? InputTokens,
    int? OutputTokens,
    JsonElement? Input,
    JsonElement? Output,
    JsonElement? Attributes,
    IngestTrace? Trace);

/// <summary>Validated trace-level fields.</summary>
public sealed record IngestTrace(
    string? Name,
    string? UserRef,
    string? SessionRef,
    IReadOnlyList<string> Tags,
    JsonElement? Metadata);

/// <summary>
/// One accepted request on the ingest stream. The project and retention come
/// from the authenticated API key — never from the request body.
/// </summary>
public sealed record IngestEnvelope(
    int Version,
    Guid ProjectId,
    short RetentionDays,
    Guid KeyId,
    DateTimeOffset ReceivedAt,
    IReadOnlyList<IngestSpan> Spans)
{
    /// <summary>Current envelope format.</summary>
    public const int CurrentVersion = 1;
}
