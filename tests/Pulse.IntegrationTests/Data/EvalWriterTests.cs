using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Pulse.Core.Ingest;
using Pulse.Data.Evals;
using Pulse.Data.Ingest;
using Pulse.Data.Tenancy;
using Pulse.IntegrationTests.Infrastructure;

namespace Pulse.IntegrationTests.Data;

/// <summary>
/// Rule evaluators run as the worker stores a batch: every new model call is
/// checked once, in the same transaction (docs/decisions/0044).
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
}
