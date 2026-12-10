using System.Text.Json;

namespace Pulse.Core.Ingest;

/// <summary>
/// Rules for dead letters: stream entries the workers accepted but could not
/// store (docs/decisions/0041).
/// </summary>
public static class DeadLetters
{
    /// <summary>Dead letters kept per project; later ones are only counted.</summary>
    public const int MaxPerProject = 1_000;

    /// <summary>The longest a dead letter is kept after Pulse received it: as long as the API accepts a span after it started.</summary>
    public static readonly TimeSpan MaxKeep = TimeSpan.FromDays(7);

    /// <summary>Dead letters per page of the list.</summary>
    public const int PageSize = 50;

    /// <summary>Distinct span names kept per dead letter, for the list.</summary>
    public const int MaxNames = 5;

    /// <summary>The longest error kept.</summary>
    public const int MaxErrorLength = 1_000;

    /// <summary>The longest stream entry id (<c>milliseconds-sequence</c>).</summary>
    public const int MaxEntryIdLength = 64;

    /// <summary>
    /// When a dead letter is deleted: at the end of the retention its traces
    /// would have had, and never more than <see cref="MaxKeep"/> after Pulse
    /// received it.
    /// </summary>
    public static DateTimeOffset ExpiresAt(DateTimeOffset receivedAt, short retentionDays)
    {
        var retention = TimeSpan.FromDays(Math.Max((short)0, retentionDays));
        return receivedAt + (retention < MaxKeep ? retention : MaxKeep);
    }

    /// <summary>
    /// An error as stored: at most <see cref="MaxErrorLength"/> characters and no
    /// NUL characters, which PostgreSQL refuses in text.
    /// </summary>
    public static string StoredError(string? error)
    {
        var text = string.IsNullOrWhiteSpace(error) ? "Unknown error." : Clean(error);
        return text.Length > MaxErrorLength ? text[..MaxErrorLength] : text;
    }

    /// <summary>
    /// Reads what the list shows from a stream entry's body; <see langword="null"/>
    /// when the body is not an envelope this version can read.
    /// </summary>
    public static DeadLetterSummary? Summarize(ReadOnlySpan<byte> body)
    {
        if (body.IsEmpty)
        {
            return null;
        }

        IngestEnvelope? envelope;
        try
        {
            envelope = JsonSerializer.Deserialize<IngestEnvelope>(body, IngestJson.Envelope);
        }
        catch (JsonException)
        {
            return null;
        }

        if (envelope is not { Version: IngestEnvelope.CurrentVersion } || envelope.Spans is null)
        {
            return null;
        }

        var names = new List<string>(MaxNames);
        var traces = new HashSet<Guid>();
        foreach (var span in envelope.Spans)
        {
            if (span is null)
            {
                return null;
            }

            traces.Add(span.TraceId);
            var name = Clean(span.Name ?? string.Empty);
            if (names.Count < MaxNames && name.Length > 0 && !names.Contains(name, StringComparer.Ordinal))
            {
                names.Add(name.Length > IngestLimits.MaxNameLength ? name[..IngestLimits.MaxNameLength] : name);
            }
        }

        return new DeadLetterSummary(envelope.ProjectId, envelope.ReceivedAt, envelope.RetentionDays, envelope.Spans.Count, traces.Count, names);
    }

    private static string Clean(string text) => text.Contains('\0', StringComparison.Ordinal) ? text.Replace("\0", string.Empty, StringComparison.Ordinal) : text;
}

/// <summary>What a dead letter's list row shows, read from its envelope.</summary>
/// <param name="ProjectId">The project the API recorded in the envelope.</param>
/// <param name="ReceivedAt">When the API accepted the request.</param>
/// <param name="RetentionDays">The retention its traces were given.</param>
/// <param name="Spans">Spans in the entry.</param>
/// <param name="Traces">Distinct traces among them.</param>
/// <param name="Names">Up to <see cref="DeadLetters.MaxNames"/> distinct span names, in order.</param>
public sealed record DeadLetterSummary(
    Guid ProjectId,
    DateTimeOffset ReceivedAt,
    short RetentionDays,
    int Spans,
    int Traces,
    IReadOnlyList<string> Names);
