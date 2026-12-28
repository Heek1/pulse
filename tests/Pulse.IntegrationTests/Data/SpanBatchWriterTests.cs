using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Pulse.Core.Errors;
using Pulse.Core.Ingest;
using Pulse.Core.Metrics;
using Pulse.Data.Ingest;
using Pulse.IntegrationTests.Infrastructure;

namespace Pulse.IntegrationTests.Data;

public sealed class SpanBatchWriterTests(InfrastructureFixture infrastructure) : IAsyncLifetime
{
    private static readonly Guid Trace = Guid.Parse("4bf92f35-77b3-4da6-a3ce-929d0e0e4736");

    private DataTestHost _host = null!;
    private Guid _project;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private SpanBatchWriter Writer => _host.Services.GetRequiredService<SpanBatchWriter>();

    private NpgsqlDataSource DataSource => _host.Services.GetRequiredService<NpgsqlDataSource>();

    private DateTimeOffset Now => _host.Time.GetUtcNow();

    public async ValueTask InitializeAsync()
    {
        _host = await DataTestHost.CreateAsync(infrastructure, Ct);
        _project = await _host.CreateProjectAsync(cancellationToken: Ct);
    }

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    [Fact]
    public async Task Batch_IsStoredAsSpansATraceAndModelRollups()
    {
        var result = await Writer.WriteAsync([Envelope(AgentTrace())], Ct);

        (result.Received, result.Inserted, result.Expired).ShouldBe((3, 3, 0));
        result.Traces.ShouldHaveSingleItem().SpanCount.ShouldBe(3);
        (await ScalarAsync<long>("SELECT count(*) FROM spans")).ShouldBe(3);

        await using var trace = await ReadRowAsync(
            "SELECT name, user_ref, tags, span_count, error_count, input_tokens, output_tokens, total_cost_usd, status FROM traces");
        trace.GetString(0).ShouldBe("answer_ticket");
        trace.GetString(1).ShouldBe("user-42");
        trace.GetFieldValue<string[]>(2).ShouldBe(["support"]);
        (trace.GetInt32(3), trace.GetInt32(4)).ShouldBe((3, 1));
        (trace.GetInt64(5), trace.GetInt64(6)).ShouldBe((1_600L, 700L));
        // gpt-4.1 seed price $2 / $8 per million tokens: (1 000·2 + 500·8 + 600·2 + 200·8) / 10⁶ = $0.0088.
        trace.GetDecimal(7).ShouldBe(0.0088m);
        trace.GetInt16(8).ShouldBe((short)SpanStatus.Error);

        await using var rollup = await ReadRowAsync("SELECT calls, errors, cost_usd, latency_histogram FROM rollups_minute");
        (rollup.GetInt32(0), rollup.GetInt32(1)).ShouldBe((2, 1));
        rollup.GetFieldValue<int[]>(3).Sum().ShouldBe(2);
    }

    [Fact]
    public async Task WritingTheSameBatchTwice_ChangesNothing()
    {
        var envelope = Envelope(AgentTrace());
        await Writer.WriteAsync([envelope], Ct);
        var totals = await TotalsAsync();

        var again = await Writer.WriteAsync([envelope], Ct);

        again.Inserted.ShouldBe(0);
        (await TotalsAsync()).ShouldBe(totals);
    }

    [Fact]
    public async Task MaskedCounts_AreRolledUpPerHour_OnceEvenWhenTheBatchIsRedelivered()
    {
        var spans = AgentTrace();
        using var masked = JsonDocument.Parse("""{"pulse.privacy.email": 2, "pulse.privacy.card": 1, "pulse.privacy.Nope": 5, "temperature": 0.2}""");
        using var more = JsonDocument.Parse("""{"pulse.privacy.email": 1}""");
        spans[1] = spans[1] with { Attributes = masked.RootElement.Clone() };
        spans[2] = spans[2] with { Attributes = more.RootElement.Clone() };
        var envelope = Envelope(spans);

        await Writer.WriteAsync([envelope], Ct);
        await Writer.WriteAsync([envelope], Ct);

        var rows = new List<(DateTime Bucket, string Kind, string Name, long Masked, int Spans)>();
        await using (var command = DataSource.CreateCommand("SELECT bucket, kind, span_name, masked, spans FROM privacy_rollups_hour ORDER BY kind"))
        await using (var reader = await command.ExecuteReaderAsync(Ct))
        {
            while (await reader.ReadAsync(Ct))
            {
                rows.Add((reader.GetFieldValue<DateTime>(0), reader.GetString(1), reader.GetString(2), reader.GetInt64(3), reader.GetInt32(4)));
            }
        }

        var hour = IngestAggregator.HourOf(spans[1].StartedAt).UtcDateTime;
        rows.ShouldBe([(hour, "card", "chat.completions", 1L, 1), (hour, "email", "chat.completions", 3L, 2)]);
    }

    [Fact]
    public async Task ThePromptOfAModelCall_IsStored_AndRolledUpPerVersionOnce()
    {
        var spans = AgentTrace();
        using var v3 = JsonDocument.Parse("""{"gen_ai.prompt.name": " answer_ticket ", "gen_ai.prompt.version": "3"}""");
        using var bad = JsonDocument.Parse("""{"gen_ai.prompt.name": "answer_ticket", "gen_ai.prompt.version": 2.5}""");
        spans[1] = spans[1] with { Attributes = v3.RootElement.Clone() };
        spans[2] = spans[2] with { Attributes = bad.RootElement.Clone() };
        var envelope = Envelope(spans);

        await Writer.WriteAsync([envelope], Ct);
        await Writer.WriteAsync([envelope], Ct);

        var stored = new List<(long, string?, string?)>();
        await using (var command = DataSource.CreateCommand("SELECT span_id, prompt_name, prompt_version FROM spans ORDER BY span_id"))
        await using (var reader = await command.ExecuteReaderAsync(Ct))
        {
            while (await reader.ReadAsync(Ct))
            {
                stored.Add((reader.GetInt64(0), reader.IsDBNull(1) ? null : reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2)));
            }
        }

        stored.ShouldBe([(1L, null, null), (2L, "answer_ticket", "3"), (3L, "answer_ticket", null)]);

        var rows = new List<(string Version, string Model, int Calls, int Priced, int Errors, long Input, int Histogram)>();
        await using (var command = DataSource.CreateCommand(
            """
            SELECT prompt_version, model, calls, priced_calls, errors, input_tokens, cardinality(latency_histogram)
            FROM prompt_rollups_hour WHERE prompt_name = 'answer_ticket' ORDER BY prompt_version
            """))
        await using (var reader = await command.ExecuteReaderAsync(Ct))
        {
            while (await reader.ReadAsync(Ct))
            {
                rows.Add((reader.GetString(0), reader.GetString(1), reader.GetInt32(2), reader.GetInt32(3), reader.GetInt32(4), reader.GetInt64(5), reader.GetInt32(6)));
            }
        }

        rows.Count.ShouldBe(2);
        rows[0].ShouldBe(("", spans[2].Model!, 1, 1, 1, 600L, LatencyHistogram.BucketCount));
        rows[1].ShouldBe(("3", spans[1].Model!, 1, 1, 0, 1_000L, LatencyHistogram.BucketCount));
    }

    [Fact]
    public async Task SpansOfOneTrace_ArrivingOnDifferentDays_ShareOneTraceRowAndPartition()
    {
        var spans = AgentTrace();
        await Writer.WriteAsync([Envelope([spans[1], spans[2]])], Ct);

        _host.Time.Advance(TimeSpan.FromDays(1)); // the root span arrives the next day
        await Writer.WriteAsync([Envelope([spans[0]])], Ct);

        (await ScalarAsync<long>("SELECT count(*) FROM traces")).ShouldBe(1);
        (await ScalarAsync<int>("SELECT span_count FROM traces")).ShouldBe(3);
        (await ScalarAsync<string>("SELECT name FROM traces")).ShouldBe("answer_ticket");
        (await ScalarAsync<long>("SELECT count(DISTINCT tableoid) FROM spans")).ShouldBe(1);
        (await ScalarAsync<string>("SELECT DISTINCT tableoid::regclass::text FROM spans")).ShouldBe("spans_r30_20261202");
    }

    [Fact]
    public async Task CachedInput_IsPricedAtTheCacheRate_AndWhatItSavedIsKept()
    {
        _host.Time.Advance(TimeSpan.FromDays(10)); // 2026-12-12: gpt-4.1 has a cached-input price ($0.50) from 2026-12-11
        var spans = AgentTrace();
        using var cache = JsonDocument.Parse("""{"gen_ai.usage.cache_read.input_tokens": 800}""");
        spans[1] = spans[1] with { Attributes = cache.RootElement.Clone() };

        await Writer.WriteAsync([Envelope(spans)], Ct);

        // 200 plain input × $2 + 800 read × $0.50 + 500 output × $8 = $0.0048; all input at $2 would cost $0.0012 more.
        await using (var call = await ReadRowAsync("SELECT cache_read_tokens, cache_write_tokens, cache_saved_usd, cost_usd FROM spans WHERE span_id = 2"))
        {
            (call.GetInt32(0), call.GetInt32(1), call.GetDecimal(2), call.GetDecimal(3)).ShouldBe((800, 0, 0.0012m, 0.0048m));
        }

        await using (var retry = await ReadRowAsync("SELECT cache_read_tokens, cache_saved_usd, cost_usd FROM spans WHERE span_id = 3"))
        {
            (retry.IsDBNull(0), retry.IsDBNull(1), retry.GetDecimal(2)).ShouldBe((true, true, 0.0028m));
        }

        await using var rollup = await ReadRowAsync(
            "SELECT sum(cache_read_tokens), sum(cache_write_tokens), sum(cache_saved_usd), sum(cost_usd) FROM rollups_minute");
        (rollup.GetInt64(0), rollup.GetInt64(1), rollup.GetDecimal(2), rollup.GetDecimal(3)).ShouldBe((800L, 0L, 0.0012m, 0.0076m));
    }

    [Fact]
    public async Task TheFirstTokenOfAStreamedCall_IsKept_AndAddedToItsMinute_Once()
    {
        var spans = AgentTrace();
        using var streamed = JsonDocument.Parse("""{"pulse.time_to_first_token_ms": 300}""");
        using var impossible = JsonDocument.Parse("""{"pulse.time_to_first_token_ms": 86400000}""");
        spans[0] = spans[0] with { Attributes = streamed.RootElement.Clone() }; // the agent's own span is no model call
        spans[1] = spans[1] with { Attributes = streamed.RootElement.Clone() };
        spans[2] = spans[2] with { Attributes = impossible.RootElement.Clone() };

        await Writer.WriteAsync([Envelope(spans)], Ct);
        await Writer.WriteAsync([Envelope(spans)], Ct);

        (await ScalarAsync<long>("SELECT count(*) FROM spans WHERE first_token_ms IS NOT NULL")).ShouldBe(1);
        (await ScalarAsync<double>("SELECT first_token_ms FROM spans WHERE span_id = 2")).ShouldBe(300);
        var histogram = await ScalarAsync<int[]>("SELECT pulse_sum_histograms(first_token_histogram) FROM rollups_minute");
        histogram.Sum().ShouldBe(1);
        histogram[LatencyHistogram.BucketOf(300)].ShouldBe(1);

        // A later batch of the same minute adds to it, and one without streaming leaves it as it is.
        await Writer.WriteAsync([Envelope([spans[1] with { SpanId = 12 }])], Ct);
        await Writer.WriteAsync([Envelope([spans[1] with { SpanId = 13, Attributes = null }])], Ct);
        (await ScalarAsync<int[]>("SELECT pulse_sum_histograms(first_token_histogram) FROM rollups_minute"))[LatencyHistogram.BucketOf(300)].ShouldBe(2);
    }

    [Fact]
    public async Task AFailedSpan_IsStoredWithWhatTellsItsErrorApart()
    {
        await Writer.WriteAsync([Envelope(AgentTrace())], Ct);

        (await ScalarAsync<long>("SELECT count(*) FROM spans WHERE error_fingerprint IS NOT NULL")).ShouldBe(1);
        (await ScalarAsync<Guid>("SELECT error_fingerprint FROM spans WHERE span_id = 3"))
            .ShouldBe(ErrorFingerprint.Of(SpanKind.Llm, "chat.completions", "rate limited"));
    }

    [Fact]
    public async Task UnknownModels_AreStoredWithoutACost()
    {
        var span = AgentTrace()[1] with { Model = "experimental-model" };

        await Writer.WriteAsync([Envelope([span])], Ct);

        (await ScalarAsync<object>("SELECT cost_usd FROM spans")).ShouldBe(DBNull.Value);
        (await ScalarAsync<decimal>("SELECT total_cost_usd FROM traces")).ShouldBe(0m);
        (await ScalarAsync<decimal>("SELECT cost_usd FROM rollups_minute")).ShouldBe(0m);
    }

    [Fact]
    public async Task SpansPastTheirRetention_AreSkipped()
    {
        var envelope = Envelope(AgentTrace()) with { RetentionDays = 1, ReceivedAt = Now.AddDays(-5) };

        var result = await Writer.WriteAsync([envelope], Ct);

        (result.Received, result.Inserted, result.Expired).ShouldBe((3, 0, 3));
        result.Traces.ShouldBeEmpty();
        (await ScalarAsync<long>("SELECT count(*) FROM spans")).ShouldBe(0);
    }

    [Fact]
    public async Task ABacklogOlderThanTheMaintenanceWindow_GetsItsPartitionCreated()
    {
        var envelope = Envelope(AgentTrace()) with { ReceivedAt = Now.AddDays(-4) }; // 2026-11-28: never pre-created

        await Writer.WriteAsync([envelope], Ct);

        (await ScalarAsync<string>("SELECT DISTINCT tableoid::regclass::text FROM spans")).ShouldBe("spans_r30_20261128");
        (await ScalarAsync<string>("SELECT tableoid::regclass::text FROM traces")).ShouldBe("traces_r30_20261128");
    }

    private IngestEnvelope Envelope(IReadOnlyList<IngestSpan> spans) =>
        new(IngestEnvelope.CurrentVersion, _project, 30, Guid.CreateVersion7(), Now, spans);

    /// <summary>An agent step with two model calls, one of which failed.</summary>
    private List<IngestSpan> AgentTrace()
    {
        var start = Now.AddSeconds(-10);
        using var metadata = JsonDocument.Parse("""{"plan":"pro"}""");
        var root = new IngestSpan(
            Trace, 1, null, SpanKind.Agent, "answer_ticket", start, start.AddSeconds(3), SpanStatus.Ok, null,
            null, null, null, null, null, null, null,
            new IngestTrace("answer_ticket", "user-42", null, ["support"], metadata.RootElement.Clone()));
        var call = new IngestSpan(
            Trace, 2, 1, SpanKind.Llm, "chat.completions", start.AddMilliseconds(100), start.AddMilliseconds(1_300), SpanStatus.Ok, null,
            "openai", "gpt-4.1-2025-04-14", 1_000, 500, null, null, null, null);
        var retry = call with { SpanId = 3, StartedAt = start.AddMilliseconds(1_400), EndedAt = start.AddMilliseconds(2_000), Status = SpanStatus.Error, ErrorMessage = "rate limited", InputTokens = 600, OutputTokens = 200 };
        return [root, call, retry];
    }

    private async Task<(long Spans, long TraceSpans, decimal Cost, long Calls)> TotalsAsync() => (
        await ScalarAsync<long>("SELECT count(*) FROM spans"),
        await ScalarAsync<int>("SELECT span_count FROM traces"),
        await ScalarAsync<decimal>("SELECT total_cost_usd FROM traces"),
        await ScalarAsync<int>("SELECT calls FROM rollups_minute"));

    private async Task<T> ScalarAsync<T>(string sql)
    {
        await using var command = DataSource.CreateCommand(sql);
        return (T)(await command.ExecuteScalarAsync(Ct))!;
    }

    private async Task<NpgsqlDataReader> ReadRowAsync(string sql)
    {
        var command = DataSource.CreateCommand(sql);
        var reader = await command.ExecuteReaderAsync(System.Data.CommandBehavior.CloseConnection, Ct);
        (await reader.ReadAsync(Ct)).ShouldBeTrue();
        return reader;
    }
}
