using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Pulse.Core.Ingest;

/// <summary>
/// Validates a span batch against the ingest contract and normalises it.
/// Every problem is reported with its JSON path (up to
/// <see cref="IngestLimits.MaxReportedErrors"/>), so an SDK author sees all of
/// them at once. Oversized <c>input</c>/<c>output</c> are truncated rather than
/// rejected: losing one prompt's tail is better than losing the whole batch.
/// </summary>
public static class SpanBatchValidator
{
    /// <summary>Marker property of a truncated payload.</summary>
    public const string TruncatedMarker = "pulseTruncated";

    public static SpanBatchValidation Validate(SpanBatchRequest? batch, DateTimeOffset receivedAt)
    {
        var errors = new ValidationErrors();
        if (batch?.Spans is not { } spans)
        {
            errors.Add("spans", "is required.");
            return SpanBatchValidation.Failed(errors);
        }

        if (spans.Count == 0)
        {
            errors.Add("spans", "must contain at least one span.");
            return SpanBatchValidation.Failed(errors);
        }

        if (spans.Count > IngestLimits.MaxSpans)
        {
            errors.Add("spans", Invariant($"must contain at most {IngestLimits.MaxSpans} spans; send several batches."));
            return SpanBatchValidation.Failed(errors);
        }

        var normalized = new List<IngestSpan>(spans.Count);
        var seen = new HashSet<(Guid, long)>();
        for (var i = 0; i < spans.Count; i++)
        {
            var path = Invariant($"spans[{i}]");
            var span = ValidateSpan(spans[i], path, receivedAt, errors);
            if (span is null)
            {
                continue;
            }

            if (!seen.Add((span.TraceId, span.SpanId)))
            {
                errors.Add(path + ".spanId", "duplicates another span of the same trace in this batch.");
                continue;
            }

            normalized.Add(span);
        }

        return errors.Count > 0 ? SpanBatchValidation.Failed(errors) : SpanBatchValidation.Succeeded(normalized);
    }

    /// <summary>
    /// Validates spans one at a time, for OTLP's partial success
    /// (docs/decisions/0030): a span with a problem is left out and counted, and
    /// the rest are kept.
    /// </summary>
    public static SpanPartialValidation ValidateEach(IReadOnlyList<SpanRequest> spans, DateTimeOffset receivedAt)
    {
        ArgumentNullException.ThrowIfNull(spans);
        var accepted = new List<IngestSpan>(spans.Count);
        var seen = new HashSet<(Guid, long)>();
        var rejected = 0;
        string? firstProblem = null;
        foreach (var request in spans)
        {
            var errors = new ValidationErrors();
            // The id is the client's own, echoed back; a long one is not repeated.
            var label = request.SpanId is { Length: <= 32 } id ? "span " + id : "a span";
            var span = ValidateSpan(request, label, receivedAt, errors);
            if (span is null)
            {
                rejected++;
                firstProblem ??= errors.First;
                continue;
            }

            if (!seen.Add((span.TraceId, span.SpanId)))
            {
                rejected++;
                firstProblem ??= label + " duplicates another span of the same trace in this request.";
                continue;
            }

            accepted.Add(span);
        }

        return new SpanPartialValidation(accepted, rejected, firstProblem);
    }

    private static IngestSpan? ValidateSpan(SpanRequest? span, string path, DateTimeOffset now, ValidationErrors errors)
    {
        if (span is null)
        {
            errors.Add(path, "must be an object.");
            return null;
        }

        var before = errors.Count;

        if (!TraceIds.TryParseTraceId(span.TraceId, out var traceId))
        {
            errors.Add(path + ".traceId", "must be 32 hexadecimal characters, not all zeros.");
        }

        if (!TraceIds.TryParseSpanId(span.SpanId, out var spanId))
        {
            errors.Add(path + ".spanId", "must be 16 hexadecimal characters, not all zeros.");
        }

        long? parentSpanId = null;
        if (span.ParentSpanId is not null)
        {
            if (!TraceIds.TryParseSpanId(span.ParentSpanId, out var parent))
            {
                errors.Add(path + ".parentSpanId", "must be 16 hexadecimal characters, not all zeros.");
            }
            else if (parent == spanId)
            {
                errors.Add(path + ".parentSpanId", "must differ from spanId.");
            }
            else
            {
                parentSpanId = parent;
            }
        }

        if (!SpanWireNames.TryParseKind(span.Kind, out var kind))
        {
            errors.Add(path + ".kind", "must be one of: llm, tool, retrieval, chain, agent.");
        }

        var name = Text(span.Name, path + ".name", IngestLimits.MaxNameLength, required: true, errors);
        ValidateTimes(span, path, now, errors);

        if (!SpanWireNames.TryParseStatus(span.Status, out var status))
        {
            errors.Add(path + ".status", "must be one of: ok, error.");
        }

        var provider = Token(span.Provider, path + ".provider", IngestLimits.MaxProviderLength, errors)?.ToLowerInvariant();
        var model = Token(span.Model, path + ".model", IngestLimits.MaxModelLength, errors);
        var inputTokens = Tokens(span.InputTokens, path + ".inputTokens", errors);
        var outputTokens = Tokens(span.OutputTokens, path + ".outputTokens", errors);
        var attributes = JsonObject(span.Attributes, path + ".attributes", IngestLimits.MaxAttributes, IngestLimits.MaxAttributesBytes, errors);
        var trace = ValidateTrace(span.Trace, path + ".trace", errors);

        if (errors.Count > before)
        {
            return null;
        }

        return new IngestSpan(
            traceId,
            spanId,
            parentSpanId,
            kind,
            name!,
            span.StartedAt!.Value.ToUniversalTime(),
            span.EndedAt!.Value.ToUniversalTime(),
            status,
            Truncate(span.ErrorMessage, IngestLimits.MaxErrorMessageLength),
            provider,
            model,
            inputTokens,
            outputTokens,
            Content(span.Input),
            Content(span.Output),
            attributes,
            trace);
    }

    private static void ValidateTimes(SpanRequest span, string path, DateTimeOffset now, ValidationErrors errors)
    {
        if (span.StartedAt is not { } started)
        {
            errors.Add(path + ".startedAt", "is required.");
        }
        else if (started < now - IngestLimits.MaxAge)
        {
            errors.Add(path + ".startedAt", "must be within the last 7 days.");
        }

        if (span.EndedAt is not { } ended)
        {
            errors.Add(path + ".endedAt", "is required.");
        }
        else if (ended > now + IngestLimits.MaxClockSkew)
        {
            errors.Add(path + ".endedAt", "is in the future; check the sending machine's clock.");
        }

        if (span.StartedAt is { } start && span.EndedAt is { } end)
        {
            if (end < start)
            {
                errors.Add(path + ".endedAt", "must not be earlier than startedAt.");
            }
            else if (end - start > IngestLimits.MaxDuration)
            {
                errors.Add(path + ".endedAt", "must be at most 24 hours after startedAt.");
            }
        }
    }

    private static IngestTrace? ValidateTrace(TraceRequest? trace, string path, ValidationErrors errors)
    {
        if (trace is null)
        {
            return null;
        }

        var name = Text(trace.Name, path + ".name", IngestLimits.MaxNameLength, required: false, errors);
        var userRef = Text(trace.UserRef, path + ".userRef", IngestLimits.MaxRefLength, required: false, errors);
        var sessionRef = Text(trace.SessionRef, path + ".sessionRef", IngestLimits.MaxRefLength, required: false, errors);
        var metadata = JsonObject(trace.Metadata, path + ".metadata", IngestLimits.MaxAttributes, IngestLimits.MaxMetadataBytes, errors);

        var tags = new List<string>();
        if (trace.Tags is { } given)
        {
            if (given.Count > IngestLimits.MaxTags)
            {
                errors.Add(path + ".tags", Invariant($"must contain at most {IngestLimits.MaxTags} tags."));
            }
            else
            {
                for (var i = 0; i < given.Count; i++)
                {
                    var tag = Text(given[i], Invariant($"{path}.tags[{i}]"), IngestLimits.MaxTagLength, required: true, errors);
                    if (tag is not null && !tags.Contains(tag, StringComparer.Ordinal))
                    {
                        tags.Add(tag);
                    }
                }
            }
        }

        return new IngestTrace(name, userRef, sessionRef, tags, metadata);
    }

    /// <summary>Trimmed text without control characters, within a length limit.</summary>
    private static string? Text(string? value, string path, int maxLength, bool required, ValidationErrors errors)
    {
        var trimmed = value?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            if (required)
            {
                errors.Add(path, "is required.");
            }

            return null;
        }

        if (trimmed.Length > maxLength)
        {
            errors.Add(path, Invariant($"must be at most {maxLength} characters."));
            return null;
        }

        if (trimmed.Any(char.IsControl))
        {
            errors.Add(path, "must not contain control characters.");
            return null;
        }

        return trimmed;
    }

    /// <summary>An identifier such as a provider or model name: printable ASCII, no spaces.</summary>
    private static string? Token(string? value, string path, int maxLength, ValidationErrors errors)
    {
        if (value is null)
        {
            return null;
        }

        if (value.Length == 0 || value.Length > maxLength || value.Any(c => c is < '!' or > '~'))
        {
            errors.Add(path, Invariant($"must be 1–{maxLength} printable ASCII characters without spaces."));
            return null;
        }

        return value;
    }

    private static int? Tokens(long? value, string path, ValidationErrors errors)
    {
        if (value is null)
        {
            return null;
        }

        if (value is < 0 or > IngestLimits.MaxTokens)
        {
            errors.Add(path, Invariant($"must be between 0 and {IngestLimits.MaxTokens}."));
            return null;
        }

        return (int)value.Value;
    }

    private static JsonElement? JsonObject(JsonElement? value, string path, int maxProperties, int maxBytes, ValidationErrors errors)
    {
        if (value is not { } element || element.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            errors.Add(path, "must be a JSON object.");
            return null;
        }

        if (element.EnumerateObject().Count() > maxProperties)
        {
            errors.Add(path, Invariant($"must have at most {maxProperties} properties."));
            return null;
        }

        if (Encoding.UTF8.GetByteCount(element.GetRawText()) > maxBytes)
        {
            errors.Add(path, Invariant($"must be at most {maxBytes / 1024} KiB."));
            return null;
        }

        return element.Clone();
    }

    /// <summary>Any JSON; payloads above the limit become a marked, truncated preview.</summary>
    private static JsonElement? Content(JsonElement? value)
    {
        if (value is not { } element || element.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        var raw = element.GetRawText();
        var size = Encoding.UTF8.GetByteCount(raw);
        if (size <= IngestLimits.MaxContentBytes)
        {
            return element.Clone();
        }

        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteBoolean(TruncatedMarker, true);
            writer.WriteNumber("originalBytes", size);
            writer.WriteString("preview", Truncate(raw, IngestLimits.TruncatedPreviewLength));
            writer.WriteEndObject();
        }

        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }

    private static string? Truncate(string? value, int maxLength)
    {
        if (value is null || value.Length <= maxLength)
        {
            return value;
        }

        var cut = maxLength - 1;
        if (char.IsHighSurrogate(value[cut - 1]))
        {
            cut--;
        }

        return string.Concat(value.AsSpan(0, cut), "…");
    }

    private static string Invariant(FormattableString value) => value.ToString(CultureInfo.InvariantCulture);
}

/// <summary>Result of <see cref="SpanBatchValidator.Validate"/>.</summary>
public sealed class SpanBatchValidation
{
    private SpanBatchValidation(IReadOnlyList<IngestSpan> spans, IReadOnlyDictionary<string, string[]> errors)
    {
        Spans = spans;
        Errors = errors;
    }

    /// <summary>Normalised spans; empty when invalid.</summary>
    public IReadOnlyList<IngestSpan> Spans { get; }

    /// <summary>Problems by JSON path, in the shape of RFC 9457 validation problems.</summary>
    public IReadOnlyDictionary<string, string[]> Errors { get; }

    public bool IsValid => Errors.Count == 0;

    internal static SpanBatchValidation Succeeded(IReadOnlyList<IngestSpan> spans) =>
        new(spans, new Dictionary<string, string[]>(StringComparer.Ordinal));

    internal static SpanBatchValidation Failed(ValidationErrors errors) => new([], errors.ToDictionary());
}

/// <summary>Result of <see cref="SpanBatchValidator.ValidateEach"/>.</summary>
/// <param name="Spans">The spans that passed, normalised.</param>
/// <param name="Rejected">How many spans were left out.</param>
/// <param name="FirstProblem">What was wrong with the first span left out.</param>
public sealed record SpanPartialValidation(IReadOnlyList<IngestSpan> Spans, int Rejected, string? FirstProblem);

/// <summary>Collects validation messages by path, up to a fixed number.</summary>
internal sealed class ValidationErrors
{
    private readonly Dictionary<string, List<string>> _errors = new(StringComparer.Ordinal);
    private int _dropped;

    public int Count { get; private set; }

    /// <summary>The first problem, as one sentence.</summary>
    public string? First { get; private set; }

    public void Add(string path, string message)
    {
        Count++;
        First ??= path + " " + message;
        if (Count > IngestLimits.MaxReportedErrors)
        {
            _dropped++;
            return;
        }

        if (!_errors.TryGetValue(path, out var messages))
        {
            messages = [];
            _errors[path] = messages;
        }

        messages.Add(message);
    }

    public Dictionary<string, string[]> ToDictionary()
    {
        var result = _errors.ToDictionary(pair => pair.Key, pair => pair.Value.ToArray(), StringComparer.Ordinal);
        if (_dropped > 0)
        {
            result["$"] = [string.Create(CultureInfo.InvariantCulture, $"{_dropped} more problems were not listed.")];
        }

        return result;
    }
}
