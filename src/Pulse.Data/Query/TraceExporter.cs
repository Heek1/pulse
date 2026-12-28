using System.Text;
using System.Text.Json;
using Npgsql;
using Pulse.Core.Feedback;
using Pulse.Core.Ingest;
using Pulse.Core.Query;

namespace Pulse.Data.Query;

/// <summary>What an export wrote.</summary>
/// <param name="Traces">Trace lines written.</param>
/// <param name="Next">Where to continue, when the export stopped at <see cref="TraceExporter.MaxTraces"/>.</param>
public sealed record ExportResult(int Traces, TraceCursor? Next);

/// <summary>
/// Writes a project's traces as JSON Lines, oldest first, one trace per line
/// with its spans (docs/decisions/0031). Rows are streamed from PostgreSQL to
/// the output as they are read, so an export never holds more than one trace.
/// </summary>
public sealed class TraceExporter(NpgsqlDataSource dataSource)
{
    /// <summary>Traces one request writes; the last line then says where to continue.</summary>
    public const int MaxTraces = 10_000;

    private const int CommandTimeoutSeconds = 300;

    // Columns of the query below, in order.
    private const int TraceId = 0, Day = 1, Name = 2, Started = 3, Ended = 4, Status = 5, UserRef = 6, SessionRef = 7, Tags = 8,
        SpanCount = 9, ErrorCount = 10, InputTokens = 11, OutputTokens = 12, Cost = 13, Metadata = 14,
        SpanId = 15, ParentSpanId = 16, SpanKindColumn = 17, SpanName = 18, SpanStarted = 19, SpanEnded = 20, SpanStatusColumn = 21,
        ErrorMessage = 22, Provider = 23, Model = 24, SpanInputTokens = 25, SpanOutputTokens = 26, SpanCost = 27, Attributes = 28,
        Input = 29, Output = 30, CacheRead = 31, CacheWrite = 32, CacheSaved = 33,
        Rating = 34, Comment = 35, RatedAt = 36, FirstTokenMs = 37;

    public async Task<ExportResult> WriteAsync(
        Guid projectId, TraceFilter filter, TraceCursor? after, bool content, Stream output, int maxTraces, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxTraces, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxTraces, MaxTraces);

        await using var command = dataSource.CreateCommand();
        command.CommandTimeout = CommandTimeoutSeconds;
        var sql = new StringBuilder(
            """
            WITH chosen AS (
                SELECT t.project_id, t.retention_days, t.day, t.trace_id, t.name, t.started_at, t.ended_at, t.status,
                       t.user_ref, t.session_ref, t.tags, t.span_count, t.error_count, t.input_tokens, t.output_tokens,
                       t.total_cost_usd, t.metadata
                FROM traces t

            """);
        TraceReader.AppendWhere(sql, command, projectId, filter);
        if (after is { } cursor)
        {
            sql.AppendLine("      AND (t.started_at, t.trace_id) > (@after_started, @after_trace)");
            command.Parameters.Add(new NpgsqlParameter<DateTime>("after_started", cursor.StartedAt.UtcDateTime));
            command.Parameters.Add(new NpgsqlParameter<Guid>("after_trace", cursor.TraceId));
        }

        // One fixed fragment either way; content is left out in the database, not after reading it.
        var contentColumns = content ? "s.input::text, s.output::text" : "NULL::text, NULL::text";
        var commentColumn = content ? "f.comment" : "NULL::text";
        sql.Append(
            $"""
                ORDER BY t.started_at, t.trace_id
                LIMIT @limit
            )
            SELECT c.trace_id, c.day, c.name, c.started_at, c.ended_at, c.status, c.user_ref, c.session_ref, c.tags,
                   c.span_count, c.error_count, c.input_tokens, c.output_tokens, c.total_cost_usd, c.metadata::text,
                   s.span_id, s.parent_span_id, s.kind, s.name, s.started_at, s.ended_at, s.status, s.error_message,
                   s.provider, s.model, s.input_tokens, s.output_tokens, s.cost_usd, s.attributes::text, {contentColumns},
                   s.cache_read_tokens, s.cache_write_tokens, s.cache_saved_usd, f.rating, {commentColumn}, f.rated_at, s.first_token_ms
            FROM chosen c
            LEFT JOIN trace_feedback f ON f.project_id = c.project_id AND f.trace_id = c.trace_id
            LEFT JOIN spans s ON s.project_id = c.project_id AND s.trace_id = c.trace_id
                AND s.day = c.day AND s.retention_days = c.retention_days
            ORDER BY c.started_at, c.trace_id, c.day, s.started_at, s.span_id
            """);
        command.Parameters.Add(new NpgsqlParameter<int>("limit", maxTraces + 1));
        command.CommandText = sql.ToString();

        await using var writer = new Utf8JsonWriter(output);
        var written = 0;
        (Guid Id, DateOnly Day)? current = null;
        TraceCursor? last = null;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                var key = (reader.GetGuid(TraceId), reader.GetFieldValue<DateOnly>(Day));
                if (current != key)
                {
                    if (current is not null)
                    {
                        await EndTraceAsync(writer, output, ++written, cancellationToken);
                    }

                    if (written == maxTraces)
                    {
                        // One more trace matched: say where to continue.
                        writer.WriteStartObject();
                        writer.WriteString("next", last!.Value.Encode());
                        writer.WriteEndObject();
                        await EndLineAsync(writer, output, cancellationToken);
                        return new ExportResult(written, last);
                    }

                    current = key;
                    last = new TraceCursor(Utc(reader, Started), key.Item1);
                    StartTrace(writer, reader, content);
                }

                if (!reader.IsDBNull(SpanId))
                {
                    WriteSpan(writer, reader, content);
                }
            }
        }

        if (current is not null)
        {
            await EndTraceAsync(writer, output, ++written, cancellationToken);
        }

        await output.FlushAsync(cancellationToken);
        return new ExportResult(written, null);
    }

    private static void StartTrace(Utf8JsonWriter writer, NpgsqlDataReader reader, bool content)
    {
        writer.WriteStartObject();
        writer.WriteString("traceId", TraceIds.FormatTraceId(reader.GetGuid(TraceId)));
        WriteText(writer, "name", reader, Name);
        writer.WriteString("startedAt", Utc(reader, Started));
        if (reader.IsDBNull(Ended))
        {
            writer.WriteNull("endedAt");
        }
        else
        {
            writer.WriteString("endedAt", Utc(reader, Ended));
        }

        writer.WriteString("status", SpanWireNames.Format((SpanStatus)reader.GetInt16(Status)));
        WriteText(writer, "userRef", reader, UserRef);
        WriteText(writer, "sessionRef", reader, SessionRef);
        writer.WriteStartArray("tags");
        foreach (var tag in reader.GetFieldValue<string[]>(Tags))
        {
            writer.WriteStringValue(tag);
        }

        writer.WriteEndArray();
        WriteJson(writer, "metadata", reader, Metadata);
        writer.WriteNumber("spanCount", reader.GetInt32(SpanCount));
        writer.WriteNumber("errorCount", reader.GetInt32(ErrorCount));
        writer.WriteNumber("inputTokens", reader.GetInt64(InputTokens));
        writer.WriteNumber("outputTokens", reader.GetInt64(OutputTokens));
        writer.WriteNumber("costUsd", reader.GetDecimal(Cost));
        WriteFeedback(writer, reader, content);
        writer.WriteStartArray("spans");
    }

    /// <summary>The trace's rating; its comment is content, so it is written only with content.</summary>
    private static void WriteFeedback(Utf8JsonWriter writer, NpgsqlDataReader reader, bool content)
    {
        if (reader.IsDBNull(Rating))
        {
            writer.WriteNull("feedback");
            return;
        }

        writer.WriteStartObject("feedback");
        writer.WriteString("rating", FeedbackWireNames.Format((FeedbackRating)reader.GetInt16(Rating)));
        writer.WriteString("ratedAt", Utc(reader, RatedAt));
        if (content)
        {
            WriteText(writer, "comment", reader, Comment);
        }

        writer.WriteEndObject();
    }

    private static void WriteSpan(Utf8JsonWriter writer, NpgsqlDataReader reader, bool content)
    {
        writer.WriteStartObject();
        writer.WriteString("spanId", TraceIds.FormatSpanId(reader.GetInt64(SpanId)));
        if (reader.IsDBNull(ParentSpanId))
        {
            writer.WriteNull("parentSpanId");
        }
        else
        {
            writer.WriteString("parentSpanId", TraceIds.FormatSpanId(reader.GetInt64(ParentSpanId)));
        }

        writer.WriteString("kind", SpanWireNames.Format((SpanKind)reader.GetInt16(SpanKindColumn)));
        writer.WriteString("name", reader.GetString(SpanName));
        writer.WriteString("startedAt", Utc(reader, SpanStarted));
        writer.WriteString("endedAt", Utc(reader, SpanEnded));
        writer.WriteString("status", SpanWireNames.Format((SpanStatus)reader.GetInt16(SpanStatusColumn)));
        WriteText(writer, "errorMessage", reader, ErrorMessage);
        WriteText(writer, "provider", reader, Provider);
        WriteText(writer, "model", reader, Model);
        WriteNumber(writer, "inputTokens", reader, SpanInputTokens);
        WriteNumber(writer, "outputTokens", reader, SpanOutputTokens);
        WriteDecimal(writer, "costUsd", reader, SpanCost);
        WriteNumber(writer, "cacheReadTokens", reader, CacheRead);
        WriteNumber(writer, "cacheWriteTokens", reader, CacheWrite);
        WriteDecimal(writer, "cacheSavedUsd", reader, CacheSaved);
        if (reader.IsDBNull(FirstTokenMs))
        {
            writer.WriteNull("firstTokenMs");
        }
        else
        {
            writer.WriteNumber("firstTokenMs", Math.Round(reader.GetDouble(FirstTokenMs), 2));
        }

        WriteJson(writer, "attributes", reader, Attributes);
        if (content)
        {
            WriteJson(writer, "input", reader, Input);
            WriteJson(writer, "output", reader, Output);
        }

        writer.WriteEndObject();
    }

    private static async Task EndTraceAsync(Utf8JsonWriter writer, Stream output, int written, CancellationToken cancellationToken)
    {
        writer.WriteEndArray();
        writer.WriteEndObject();
        await EndLineAsync(writer, output, cancellationToken);

        // Send what is ready now and then, so a long export shows progress.
        if (written % 100 == 0)
        {
            await output.FlushAsync(cancellationToken);
        }
    }

    private static async Task EndLineAsync(Utf8JsonWriter writer, Stream output, CancellationToken cancellationToken)
    {
        await writer.FlushAsync(cancellationToken);
        await output.WriteAsync("\n"u8.ToArray(), cancellationToken);
        writer.Reset();
    }

    private static void WriteText(Utf8JsonWriter writer, string name, NpgsqlDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal))
        {
            writer.WriteNull(name);
        }
        else
        {
            writer.WriteString(name, reader.GetString(ordinal));
        }
    }

    private static void WriteDecimal(Utf8JsonWriter writer, string name, NpgsqlDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal))
        {
            writer.WriteNull(name);
        }
        else
        {
            writer.WriteNumber(name, reader.GetDecimal(ordinal));
        }
    }

    private static void WriteNumber(Utf8JsonWriter writer, string name, NpgsqlDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal))
        {
            writer.WriteNull(name);
        }
        else
        {
            writer.WriteNumber(name, reader.GetInt32(ordinal));
        }
    }

    /// <summary>A <c>jsonb</c> column as JSON, as stored.</summary>
    private static void WriteJson(Utf8JsonWriter writer, string name, NpgsqlDataReader reader, int ordinal)
    {
        writer.WritePropertyName(name);
        if (reader.IsDBNull(ordinal))
        {
            writer.WriteNullValue();
        }
        else
        {
            writer.WriteRawValue(reader.GetString(ordinal));
        }
    }

    private static DateTimeOffset Utc(NpgsqlDataReader reader, int ordinal) =>
        new(DateTime.SpecifyKind(reader.GetFieldValue<DateTime>(ordinal), DateTimeKind.Utc));
}
