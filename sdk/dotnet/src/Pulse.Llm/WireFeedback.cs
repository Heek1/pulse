using System.Buffers;
using System.Text.Json;

namespace Pulse.Llm;

/// <summary>What a person thought of one trace's answer, in the shape of the feedback API (docs/api/ingest.md).</summary>
internal sealed record WireFeedback(string TraceId, string Rating, string? Comment)
{
    /// <summary>Characters of a comment the API keeps.</summary>
    public const int MaxCommentLength = 2_000;

    private const int TraceIdLength = 32;

    /// <summary>
    /// The feedback to send, or <see langword="null"/> when there is none. Values often come
    /// straight from a web request, so a wrong one is reported, without repeating it in the
    /// log, and never throws. The comment is masked before it is cut, and left out when
    /// content capture is off.
    /// </summary>
    public static WireFeedback? Make(string? traceId, FeedbackRating rating, string? comment, IMasker? masker, bool captureContent)
    {
        if (string.IsNullOrEmpty(traceId))
        {
            return null; // the answer was given outside a trace, or in one that is not recorded
        }

        if (traceId.Length != TraceIdLength || !traceId.All(char.IsAsciiHexDigit) || traceId.All(digit => digit == '0'))
        {
            Log.Warn("feedback needs a trace id of 32 hex characters, from PulseSdk.CurrentTraceId; not sent");
            return null;
        }

        var name = rating switch
        {
            FeedbackRating.Up => "up",
            FeedbackRating.Down => "down",
            FeedbackRating.None => "none",
            _ => null,
        };
        if (name is null)
        {
            Log.Warn("a feedback rating must be a value of FeedbackRating; not sent");
            return null;
        }

        var kept = rating == FeedbackRating.None || !captureContent ? null : Text(comment, masker);
        return new WireFeedback(traceId.ToLowerInvariant(), name, kept);
    }

    /// <summary>The request body as UTF-8 JSON.</summary>
    public byte[] Body()
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, BatchExporter.WriterOptions))
        {
            writer.WriteStartObject();
            writer.WriteString("traceId", TraceId);
            writer.WriteString("rating", Rating);
            if (Comment is not null)
            {
                writer.WriteString("comment", Comment);
            }

            writer.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    private static string? Text(string? comment, IMasker? masker)
    {
        if (string.IsNullOrWhiteSpace(comment))
        {
            return null;
        }

        var counts = new Dictionary<string, object?>(StringComparer.Ordinal);
        var text = Wire.MaskedStart(Wire.WellFormed(comment.Trim()), MaxCommentLength, masker, counts).Trim();
        return text.Length switch
        {
            0 => null,
            > MaxCommentLength => Wire.Cut(text, MaxCommentLength - 1) + "…",
            _ => text,
        };
    }
}
