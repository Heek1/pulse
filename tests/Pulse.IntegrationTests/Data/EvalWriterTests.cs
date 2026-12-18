using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Pulse.Core.Evals;
using Pulse.Core.Ingest;
using Pulse.Data.Evals;
using Pulse.Data.Ingest;
using Pulse.Data.Tenancy;
using Pulse.IntegrationTests.Infrastructure;

namespace Pulse.IntegrationTests.Data;

/// <summary>
/// Rule evaluators run as the worker stores a batch: every new model call is
/// checked once, in the same transaction, and a judge's sample of them is queued
/// for grading (docs/decisions/0044).
/// </summary>
public sealed class EvalWriterTests(InfrastructureFixture infrastructure) : IAsyncLifetime
{
    private DataTestHost _host = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private SpanBatchWriter Writer => _host.Services.GetRequiredService<SpanBatchWriter>();

    private NpgsqlDataSource DataSource => _host.Services.GetRequiredService<NpgsqlDataSource>();

    private DateTimeOffset Now => _host.Time.GetUtcNow();

    public async ValueTask InitializeAsync() => _host = await DataTestHost.CreateAsync(infrastructure, Ct);

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    [Fact]
    public async Task NewModelCalls_AreChecked_ByEveryEvaluatorThatApplies()
    {
        var project = await _host.CreateProjectAsync(cancellationToken: Ct);
        var refund = await AddEvaluatorAsync(project, "contains", "refund");
        var json = await AddEvaluatorAsync(project, "json", null, spanName: "extract");
        var opus = await AddEvaluatorAsync(project, "max_length", "10", model: "claude-opus-5-5");

        var trace = Guid.CreateVersion7();
        await Writer.WriteAsync(
        [
            Envelope(project, [
                Call(trace, 1, "answer", "gpt-5", "\"Your refund is on its way.\""),
                Call(trace, 2, "extract", "gpt-5", """{"content":"```json\n{\"id\": 7}\n```"}"""),
                Call(trace, 3, "answer", "claude-opus-5-5", """[{"type":"text","text":"No."}]"""),
                Tool(trace, 4, "lookup"),
            ]),
        ], Ct);

        (await ResultsAsync(project)).ShouldBe(
        [
            new Result(refund, 1, true, "Contains \"refund\"."),
            new Result(refund, 2, false, "Does not contain \"refund\"."),
            new Result(json, 2, true, "A JSON object."),
            new Result(refund, 3, false, "Does not contain \"refund\"."),
            new Result(opus, 3, true, "3 characters, within 10."),
        ], ignoreOrder: true);
    }

    [Fact]
    public async Task ABatchStoredTwice_IsCheckedOnce()
    {
        var project = await _host.CreateProjectAsync(cancellationToken: Ct);
        await AddEvaluatorAsync(project, "contains", "refund");
        var envelope = Envelope(project, [Call(Guid.CreateVersion7(), 1, "answer", "gpt-5", "\"refund\"")]);

        await Writer.WriteAsync([envelope], Ct);
        _host.Time.Advance(TimeSpan.FromMinutes(1));
        await Writer.WriteAsync([envelope, envelope], Ct);

        (await ResultsAsync(project)).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task Verdicts_CarryThePromptTheCallRanWith()
    {
        var project = await _host.CreateProjectAsync(cancellationToken: Ct);
        await AddEvaluatorAsync(project, "contains", "refund");
        var trace = Guid.CreateVersion7();
        using var prompt = JsonDocument.Parse("""{"gen_ai.prompt.name": "answer_ticket", "gen_ai.prompt.version": 4}""");

        await Writer.WriteAsync(
        [
            Envelope(project, [
                Call(trace, 1, "answer", "gpt-5", "\"refund\"") with { Attributes = prompt.RootElement.Clone() },
                Call(trace, 2, "answer", "gpt-5", "\"refund\""),
            ]),
        ], Ct);

        await using var command = DataSource.CreateCommand(
            "SELECT span_id, prompt_name, prompt_version FROM eval_results WHERE project_id = @p ORDER BY span_id");
        command.Parameters.AddWithValue("p", project);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var rows = new List<(long, string?, string?)>();
        while (await reader.ReadAsync(Ct))
        {
            rows.Add((reader.GetInt64(0), reader.IsDBNull(1) ? null : reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2)));
        }

        rows.ShouldBe([(1L, "answer_ticket", "4"), (2L, null, null)]);
    }

    [Fact]
    public async Task CallsStoredWithoutTheirReply_AreNotChecked()
    {
        var project = await _host.CreateProjectAsync(cancellationToken: Ct);
        await AddEvaluatorAsync(project, "not_contains", "secret");
        var trace = Guid.CreateVersion7();

        await Writer.WriteAsync(
        [
            Envelope(project, [
                Call(trace, 1, "answer", "gpt-5", null),
                Call(trace, 2, "answer", "gpt-5", """{"pulseTruncated":true,"bytes":40000}"""),
            ]),
        ], Ct);

        (await ResultsAsync(project)).ShouldBeEmpty();
    }

    [Fact]
    public async Task OnlyTheProjectsOwnEnabledEvaluators_Run()
    {
        var project = await _host.CreateProjectAsync(cancellationToken: Ct);
        var other = await _host.CreateProjectAsync(cancellationToken: Ct);
        await AddEvaluatorAsync(other, "contains", "refund");
        await AddEvaluatorAsync(project, "contains", "refund", enabled: false);

        await Writer.WriteAsync([Envelope(project, [Call(Guid.CreateVersion7(), 1, "answer", "gpt-5", "\"refund\"")])], Ct);

        (await ResultsAsync(project)).ShouldBeEmpty();
        (await ResultsAsync(other)).ShouldBeEmpty();
    }

    [Fact]
    public async Task AChangedEvaluator_AppliesAfterTheCatalogRefreshes()
    {
        var project = await _host.CreateProjectAsync(cancellationToken: Ct);
        await Writer.WriteAsync([Envelope(project, [Call(Guid.CreateVersion7(), 1, "answer", "gpt-5", "\"refund\"")])], Ct);
        var added = await AddEvaluatorAsync(project, "contains", "refund");

        await Writer.WriteAsync([Envelope(project, [Call(Guid.CreateVersion7(), 1, "answer", "gpt-5", "\"refund\"")])], Ct);
        (await ResultsAsync(project)).ShouldBeEmpty(); // the catalog still holds the empty set

        _host.Time.Advance(EvaluatorCatalog.RefreshInterval);
        await Writer.WriteAsync([Envelope(project, [Call(Guid.CreateVersion7(), 1, "answer", "gpt-5", "\"refund\"")])], Ct);
        (await ResultsAsync(project)).ShouldHaveSingleItem().EvaluatorId.ShouldBe(added);
    }

    [Fact]
    public async Task ResultsThatCannotBeStored_AreDropped_NotTheBatch()
    {
        var project = await _host.CreateProjectAsync(cancellationToken: Ct);
        await AddEvaluatorAsync(project, "contains", "refund");
        await ExecuteAsync("ALTER TABLE eval_results ADD CONSTRAINT ck_test_no_poison CHECK (span_name <> 'poison')");
        var trace = Guid.CreateVersion7();

        var result = await Writer.WriteAsync(
            [Envelope(project, [Call(trace, 1, "answer", "gpt-5", "\"refund\""), Call(trace, 2, "poison", "gpt-5", "\"refund\"")])], Ct);

        result.Inserted.ShouldBe(2);
        (await ResultsAsync(project)).ShouldBeEmpty();
        (await ScalarAsync<long>($"SELECT count(*) FROM spans WHERE project_id = '{project}'")).ShouldBe(2);
    }

    [Fact]
    public async Task ADeletedProjectsResults_ArePurged()
    {
        var project = await _host.CreateProjectAsync(cancellationToken: Ct);
        await AddEvaluatorAsync(project, "contains", "refund");
        await Writer.WriteAsync([Envelope(project, [Call(Guid.CreateVersion7(), 1, "answer", "gpt-5", "\"refund\"")])], Ct);
        (await ResultsAsync(project)).ShouldHaveSingleItem();

        await ExecuteAsync(
            $"""
            WITH gone AS (DELETE FROM projects WHERE id = '{project}' RETURNING id, organization_id)
            INSERT INTO deleted_projects (project_id, organization_id, deleted_at) SELECT id, organization_id, now() FROM gone
            """);
        var purger = _host.Services.GetRequiredService<ProjectPurger>();
        for (var pass = 0; pass < 10 && !(await purger.PurgeOnceAsync(cancellationToken: Ct)).Finished; pass++)
        {
        }

        (await ResultsAsync(project)).ShouldBeEmpty();
    }

    [Fact]
    public async Task SampledCallsWithAReply_AreQueuedForTheirJudge()
    {
        var project = await _host.CreateProjectAsync(cancellationToken: Ct);
        var judge = await AddJudgeAsync(project, spanName: "answer");
        var trace = Guid.CreateVersion7();

        await Writer.WriteAsync(
        [
            Envelope(project, [
                Call(trace, 1, "answer", "gpt-5", "\"It ships tomorrow.\""),
                Call(trace, 2, "answer", "gpt-5", null),
                Call(trace, 3, "extract", "gpt-5", "\"{}\""),
                Tool(trace, 4, "answer"),
            ]),
        ], Ct);

        var queued = (await QueueAsync(project)).ShouldHaveSingleItem();
        queued.ShouldBe(new Queued(judge, trace, 1, 30, DateOnly.FromDateTime(Now.UtcDateTime), 0));
        (await ResultsAsync(project)).ShouldBeEmpty(); // a judge's results come from the worker
    }

    [Fact]
    public async Task AJudge_QueuesItsSampleOnly()
    {
        var project = await _host.CreateProjectAsync(cancellationToken: Ct);
        var judge = await AddJudgeAsync(project, samplePercent: 20);
        var trace = Guid.CreateVersion7();

        await Writer.WriteAsync([Envelope(project, [.. Enumerable.Range(1, 60).Select(span => Call(trace, span, "answer", "gpt-5", "\"Hi.\""))])], Ct);

        var expected = Enumerable.Range(1, 60).Where(span => JudgeRules.Sampled(judge, trace, span, 20)).Select(span => (long)span).ToList();
        expected.ShouldNotBeEmpty();
        (await QueueAsync(project)).Select(q => q.SpanId).ShouldBe(expected, ignoreOrder: true);
    }

    [Fact]
    public async Task ABatchStoredTwice_IsQueuedOnce()
    {
        var project = await _host.CreateProjectAsync(cancellationToken: Ct);
        await AddJudgeAsync(project);
        var envelope = Envelope(project, [Call(Guid.CreateVersion7(), 1, "answer", "gpt-5", "\"Hi.\"")]);

        await Writer.WriteAsync([envelope], Ct);
        _host.Time.Advance(EvaluatorCatalog.RefreshInterval);
        await Writer.WriteAsync([envelope, envelope], Ct);

        (await QueueAsync(project)).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task AJudge_QueuesNoMoreThanItsDailyLimitLeaves()
    {
        var project = await _host.CreateProjectAsync(cancellationToken: Ct);
        var judge = await AddJudgeAsync(project, dailyLimit: 4);
        await ExecuteAsync(
            $"""
            INSERT INTO evaluator_usage (evaluator_id, day, calls, input_tokens, output_tokens, cost_usd, unpriced)
            VALUES ('{judge}', '{DateOnly.FromDateTime(Now.UtcDateTime):yyyy-MM-dd}', 1, 0, 0, 0, 0)
            """);
        var trace = Guid.CreateVersion7();

        await Writer.WriteAsync([Envelope(project, [.. Enumerable.Range(1, 5).Select(span => Call(trace, span, "answer", "gpt-5", "\"Hi.\""))])], Ct);
        (await QueueAsync(project)).Count.ShouldBe(3); // 4 a day, 1 graded today

        _host.Time.Advance(EvaluatorCatalog.RefreshInterval);
        await Writer.WriteAsync([Envelope(project, [Call(Guid.CreateVersion7(), 1, "answer", "gpt-5", "\"Hi.\"")])], Ct);
        (await QueueAsync(project)).Count.ShouldBe(3); // the 3 waiting count too
    }

    [Fact]
    public async Task ADisabledJudge_QueuesNothing()
    {
        var project = await _host.CreateProjectAsync(cancellationToken: Ct);
        await AddJudgeAsync(project, enabled: false);

        await Writer.WriteAsync([Envelope(project, [Call(Guid.CreateVersion7(), 1, "answer", "gpt-5", "\"Hi.\"")])], Ct);

        (await QueueAsync(project)).ShouldBeEmpty();
    }

    [Fact]
    public async Task AQueueThatCannotBeWritten_IsDropped_NotTheBatch()
    {
        var project = await _host.CreateProjectAsync(cancellationToken: Ct);
        await AddJudgeAsync(project);
        await AddEvaluatorAsync(project, "contains", "hi");
        await ExecuteAsync("ALTER TABLE eval_queue ADD CONSTRAINT ck_test_no_queue CHECK (span_id < 0)");
        try
        {
            var result = await Writer.WriteAsync([Envelope(project, [Call(Guid.CreateVersion7(), 1, "answer", "gpt-5", "\"Hi.\"")])], Ct);

            result.Inserted.ShouldBe(1);
            (await ResultsAsync(project)).ShouldHaveSingleItem().Passed.ShouldBeTrue();
            (await QueueAsync(project)).ShouldBeEmpty();
        }
        finally
        {
            await ExecuteAsync("ALTER TABLE eval_queue DROP CONSTRAINT ck_test_no_queue");
        }
    }

    private async Task<Guid> AddJudgeAsync(
        Guid projectId, int samplePercent = 100, int dailyLimit = 200, string? spanName = null, bool enabled = true)
    {
        var id = Guid.CreateVersion7();
        await using var command = DataSource.CreateCommand(
            """
            INSERT INTO evaluators (id, project_id, name, kind, criterion, judge_provider, judge_model, sample_percent, daily_limit,
                                    span_name, enabled, created_at, updated_at)
            VALUES (@id, @project, 'Polite', 'judge', 'Answers politely.', 'anthropic', 'claude-haiku-5-5', @sample, @limit,
                    @span, @enabled, @now, @now)
            """);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("project", projectId);
        command.Parameters.AddWithValue("sample", samplePercent);
        command.Parameters.AddWithValue("limit", dailyLimit);
        command.Parameters.AddWithValue("span", (object?)spanName ?? DBNull.Value);
        command.Parameters.AddWithValue("enabled", enabled);
        command.Parameters.AddWithValue("now", Now);
        await command.ExecuteNonQueryAsync(Ct);
        return id;
    }

    private async Task<List<Queued>> QueueAsync(Guid projectId)
    {
        await using var command = DataSource.CreateCommand(
            "SELECT evaluator_id, trace_id, span_id, retention_days, day, attempts FROM eval_queue WHERE project_id = @p ORDER BY span_id");
        command.Parameters.AddWithValue("p", projectId);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var queued = new List<Queued>();
        while (await reader.ReadAsync(Ct))
        {
            queued.Add(new Queued(
                reader.GetGuid(0), reader.GetGuid(1), reader.GetInt64(2), reader.GetInt16(3), reader.GetFieldValue<DateOnly>(4), reader.GetInt32(5)));
        }

        return queued;
    }

    private async Task<Guid> AddEvaluatorAsync(
        Guid projectId, string rule, string? value, string? spanName = null, string? model = null, bool enabled = true)
    {
        var id = Guid.CreateVersion7();
        await using var command = DataSource.CreateCommand(
            """
            INSERT INTO evaluators (id, project_id, name, kind, rule, value, span_name, model, enabled, created_at, updated_at)
            VALUES (@id, @project, @name, 'rule', @rule, @value, @span, @model, @enabled, @now, @now)
            """);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("project", projectId);
        command.Parameters.AddWithValue("name", $"{rule} {value}");
        command.Parameters.AddWithValue("rule", rule);
        command.Parameters.AddWithValue("value", (object?)value ?? DBNull.Value);
        command.Parameters.AddWithValue("span", (object?)spanName ?? DBNull.Value);
        command.Parameters.AddWithValue("model", (object?)model ?? DBNull.Value);
        command.Parameters.AddWithValue("enabled", enabled);
        command.Parameters.AddWithValue("now", Now);
        await command.ExecuteNonQueryAsync(Ct);
        return id;
    }

    private IngestEnvelope Envelope(Guid projectId, IReadOnlyList<IngestSpan> spans) =>
        new(IngestEnvelope.CurrentVersion, projectId, 30, Guid.CreateVersion7(), Now, spans);

    private IngestSpan Call(Guid trace, long spanId, string name, string model, string? output)
    {
        var start = Now.AddSeconds(-30 + spanId);
        return new IngestSpan(
            trace, spanId, null, SpanKind.Llm, name, start, start.AddSeconds(1), SpanStatus.Ok, null,
            "openai", model, 10, 5, null, output is null ? null : JsonDocument.Parse(output).RootElement.Clone(), null, null);
    }

    private IngestSpan Tool(Guid trace, long spanId, string name)
    {
        var start = Now.AddSeconds(-30 + spanId);
        return new IngestSpan(
            trace, spanId, null, SpanKind.Tool, name, start, start.AddSeconds(1), SpanStatus.Ok, null,
            null, null, null, null, null, JsonDocument.Parse("\"refund\"").RootElement.Clone(), null, null);
    }

    private async Task<List<Result>> ResultsAsync(Guid projectId)
    {
        await using var command = DataSource.CreateCommand(
            "SELECT evaluator_id, span_id, passed, reason FROM eval_results WHERE project_id = @p ORDER BY span_id, evaluator_id");
        command.Parameters.AddWithValue("p", projectId);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var results = new List<Result>();
        while (await reader.ReadAsync(Ct))
        {
            results.Add(new Result(reader.GetGuid(0), reader.GetInt64(1), reader.GetBoolean(2), reader.GetString(3)));
        }

        return results;
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var command = DataSource.CreateCommand(sql);
        await command.ExecuteNonQueryAsync(Ct);
    }

    private async Task<T> ScalarAsync<T>(string sql)
    {
        await using var command = DataSource.CreateCommand(sql);
        return (T)(await command.ExecuteScalarAsync(Ct))!;
    }

    private sealed record Result(Guid EvaluatorId, long SpanId, bool Passed, string Reason);

    private sealed record Queued(Guid EvaluatorId, Guid TraceId, long SpanId, short RetentionDays, DateOnly Day, int Attempts);
}
