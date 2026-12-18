using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Pulse.Core.Ingest;
using Pulse.Data.Ingest;
using Pulse.Data.Tenancy;
using Pulse.IntegrationTests.Infrastructure;

namespace Pulse.IntegrationTests.Data;

/// <summary>
/// A deleted project's telemetry: later spans are dropped, and what was stored is
/// removed in bounded batches until nothing is left (docs/decisions/0037).
/// </summary>
public sealed class ProjectPurgerTests(InfrastructureFixture infrastructure) : IAsyncLifetime
{
    private static readonly Counts Nothing = new(0, 0, 0, 0, 0);

    private DataTestHost _host = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private SpanBatchWriter Writer => _host.Services.GetRequiredService<SpanBatchWriter>();

    private ProjectPurger Purger => _host.Services.GetRequiredService<ProjectPurger>();

    private NpgsqlDataSource DataSource => _host.Services.GetRequiredService<NpgsqlDataSource>();

    private DateTimeOffset Now => _host.Time.GetUtcNow();

    public async ValueTask InitializeAsync() => _host = await DataTestHost.CreateAsync(infrastructure, Ct);

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    [Fact]
    public async Task ADeletedProjectsTelemetry_IsRemovedInBatches_AndNothingElse()
    {
        var doomed = await _host.CreateProjectAsync(cancellationToken: Ct);
        var kept = await _host.CreateProjectAsync(cancellationToken: Ct);
        await Writer.WriteAsync([Envelope(doomed, traces: 3), Envelope(kept, traces: 2)], Ct);
        (await CountsAsync(doomed)).ShouldBe(new Counts(Spans: 6, Traces: 3, Rollups: 1, Privacy: 1, Prompts: 1));
        var keptBefore = await CountsAsync(kept);

        await DeleteAsync(doomed);

        var passes = new List<PurgePass>();
        do
        {
            passes.Add(await Purger.PurgeOnceAsync(batchSize: 2, Ct));
        }
        while (!passes[^1].Finished && passes.Count < 10);

        // Two rows per table and pass: spans, traces and the three rollups 2+2+1+1+1, then 2+1, then 2, then nothing left.
        passes.Select(p => p.RowsRemoved).ShouldBe([7L, 3L, 2L, 0L]);
        passes.ShouldAllBe(p => p.ProjectId == doomed);
        (await CountsAsync(doomed)).ShouldBe(Nothing);
        (await CountsAsync(kept)).ShouldBe(keptBefore);
        (await ScalarAsync<long>("SELECT count(*) FROM deleted_projects")).ShouldBe(0);
        (await Purger.PurgeOnceAsync(cancellationToken: Ct)).IsIdle.ShouldBeTrue();
    }

    [Fact]
    public async Task SpansOfADeletedProject_AreDropped_WhileTheRestOfTheBatchIsStored()
    {
        var doomed = await _host.CreateProjectAsync(cancellationToken: Ct);
        var kept = await _host.CreateProjectAsync(cancellationToken: Ct);
        await DeleteAsync(doomed);

        var result = await Writer.WriteAsync([Envelope(doomed, traces: 1), Envelope(kept, traces: 1)], Ct);

        (result.Received, result.Inserted).ShouldBe((4, 2));
        result.Traces.ShouldHaveSingleItem().Key.ProjectId.ShouldBe(kept);
        (await CountsAsync(doomed)).ShouldBe(Nothing);
        (await CountsAsync(kept)).ShouldBe(new Counts(Spans: 2, Traces: 1, Rollups: 1, Privacy: 1, Prompts: 1));
    }

    [Fact]
    public async Task APurgeInProgress_IsSkippedByOtherWorkers()
    {
        var older = await _host.CreateProjectAsync(cancellationToken: Ct);
        var newer = await _host.CreateProjectAsync(cancellationToken: Ct);
        await DeleteAsync(older);
        _host.Time.Advance(TimeSpan.FromSeconds(1));
        await DeleteAsync(newer);

        // Another worker is busy with the older project.
        await using var busy = await DataSource.OpenConnectionAsync(Ct);
        await using var transaction = await busy.BeginTransactionAsync(Ct);
        await using (var claim = new NpgsqlCommand("SELECT 1 FROM deleted_projects WHERE project_id = @p FOR UPDATE", busy, transaction))
        {
            claim.Parameters.AddWithValue("p", older);
            await claim.ExecuteScalarAsync(Ct);
        }

        var pass = await Purger.PurgeOnceAsync(cancellationToken: Ct);
        (pass.ProjectId, pass.Finished).ShouldBe((newer, true));
        (await Purger.PurgeOnceAsync(cancellationToken: Ct)).IsIdle.ShouldBeTrue(); // only the claimed one is left

        await transaction.RollbackAsync(Ct);
        (await Purger.PurgeOnceAsync(cancellationToken: Ct)).ProjectId.ShouldBe(older);
    }

    /// <summary>What the endpoint does in its transaction: a tombstone, and the project row gone.</summary>
    private async Task DeleteAsync(Guid projectId)
    {
        await using var command = DataSource.CreateCommand(
            """
            WITH gone AS (DELETE FROM projects WHERE id = @p RETURNING id, organization_id)
            INSERT INTO deleted_projects (project_id, organization_id, deleted_at) SELECT id, organization_id, @at FROM gone
            """);
        command.Parameters.AddWithValue("p", projectId);
        command.Parameters.AddWithValue("at", Now);
        (await command.ExecuteNonQueryAsync(Ct)).ShouldBe(1);
    }

    /// <summary>Traces of two spans each: an agent step and a model call that masked one email, made with a prompt.</summary>
    private IngestEnvelope Envelope(Guid projectId, int traces)
    {
        using var masked = JsonDocument.Parse("""{"pulse.privacy.email": 1, "gen_ai.prompt.name": "answer_ticket", "gen_ai.prompt.version": "3"}""");
        var start = Now.AddSeconds(-30);
        var spans = new List<IngestSpan>();
        for (var i = 0; i < traces; i++)
        {
            var trace = Guid.CreateVersion7();
            spans.Add(new IngestSpan(
                trace, 1, null, SpanKind.Agent, "answer_ticket", start, start.AddSeconds(2), SpanStatus.Ok, null,
                null, null, null, null, null, null, null, new IngestTrace("answer_ticket", null, null, [], null)));
            spans.Add(new IngestSpan(
                trace, 2, 1, SpanKind.Llm, "chat", start.AddMilliseconds(100), start.AddSeconds(1), SpanStatus.Ok, null,
                "openai", "gpt-4.1-2025-04-14", 100, 20, null, null, masked.RootElement.Clone(), null));
        }

        return new IngestEnvelope(IngestEnvelope.CurrentVersion, projectId, 30, Guid.CreateVersion7(), Now, spans);
    }

    private async Task<Counts> CountsAsync(Guid projectId)
    {
        await using var command = DataSource.CreateCommand(
            """
            SELECT (SELECT count(*) FROM spans WHERE project_id = @p),
                   (SELECT count(*) FROM traces WHERE project_id = @p),
                   (SELECT count(*) FROM rollups_minute WHERE project_id = @p),
                   (SELECT count(*) FROM privacy_rollups_hour WHERE project_id = @p),
                   (SELECT count(*) FROM prompt_rollups_hour WHERE project_id = @p)
            """);
        command.Parameters.AddWithValue("p", projectId);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        (await reader.ReadAsync(Ct)).ShouldBeTrue();
        return new Counts(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4));
    }

    private async Task<T> ScalarAsync<T>(string sql)
    {
        await using var command = DataSource.CreateCommand(sql);
        return (T)(await command.ExecuteScalarAsync(Ct))!;
    }

    private sealed record Counts(long Spans, long Traces, long Rollups, long Privacy, long Prompts);
}
