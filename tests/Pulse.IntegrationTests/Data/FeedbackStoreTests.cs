using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Pulse.Core.Feedback;
using Pulse.Core.Ingest;
using Pulse.Data.Feedback;
using Pulse.Data.Ingest;
using Pulse.IntegrationTests.Infrastructure;

namespace Pulse.IntegrationTests.Data;

/// <summary>
/// Feedback is kept once per trace, under the trace's own storage day whichever of
/// the two arrives first, and goes with the trace (docs/decisions/0051).
/// </summary>
public sealed class FeedbackStoreTests(InfrastructureFixture infrastructure) : IAsyncLifetime
{
    private DataTestHost _host = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private FeedbackStore Store => _host.Services.GetRequiredService<FeedbackStore>();

    private NpgsqlDataSource DataSource => _host.Services.GetRequiredService<NpgsqlDataSource>();

    private DateTimeOffset Now => _host.Time.GetUtcNow();

    public async ValueTask InitializeAsync() => _host = await DataTestHost.CreateAsync(infrastructure, Ct);

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    [Fact]
    public async Task ATrace_HasOneFeedback_TheLatest_UntilItIsTakenBack()
    {
        var project = await _host.CreateProjectAsync(cancellationToken: Ct);
        var other = await _host.CreateProjectAsync(cancellationToken: Ct);
        var trace = Guid.NewGuid();

        await Store.SaveAsync(project, 30, new NewFeedback(trace, FeedbackRating.Up, null), Ct);
        await Store.SaveAsync(other, 30, new NewFeedback(trace, FeedbackRating.Up, "Another project's"), Ct);
        _host.Time.Advance(TimeSpan.FromMinutes(5));
        await Store.SaveAsync(project, 30, new NewFeedback(trace, FeedbackRating.Down, "Wrong order."), Ct);

        (await RowsAsync(project)).ShouldBe([new Row(trace, 30, new DateOnly(2026, 12, 2), 0, "Wrong order.", Now)]);

        await Store.SaveAsync(project, 30, new NewFeedback(trace, null, null), Ct);
        await Store.SaveAsync(project, 30, new NewFeedback(trace, null, null), Ct); // nothing left to take back

        (await RowsAsync(project)).ShouldBeEmpty();
        (await RowsAsync(other)).Count.ShouldBe(1);
    }

    [Fact]
    public async Task Feedback_SharesItsTracesStorageDay_WhicheverComesFirst()
    {
        var project = await _host.CreateProjectAsync(retentionDays: 7, cancellationToken: Ct);
        var (quick, usual, late) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var today = new DateOnly(2026, 12, 2);

        // A quick click: the feedback is here before its trace, which arrives after midnight.
        await Store.SaveAsync(project, 7, new NewFeedback(quick, FeedbackRating.Up, null), Ct);
        await WriteAsync(project, usual, late);
        _host.Time.Advance(TimeSpan.FromHours(13)); // 2026-12-03 01:00
        await WriteAsync(project, quick);
        await Store.SaveAsync(project, 7, new NewFeedback(usual, FeedbackRating.Up, null), Ct);

        // A click days later, when Redis has forgotten the trace and the project keeps its data longer: the stored trace says.
        await _host.Services.GetRequiredService<StackExchange.Redis.IConnectionMultiplexer>().GetDatabase()
            .KeyDeleteAsync(_host.Services.GetRequiredService<Pulse.Data.Redis.RedisKeys>().TraceAssignment(project, late));
        _host.Time.Advance(TimeSpan.FromDays(3));
        await Store.SaveAsync(project, 90, new NewFeedback(late, FeedbackRating.Down, null), Ct);

        (await RowsAsync(project)).Select(r => (r.Trace, r.RetentionDays, r.Day)).ShouldBe(
            [(quick, (short)7, today), (usual, (short)7, today), (late, (short)7, today)], ignoreOrder: true);
        (await ScalarAsync<long>("SELECT count(*) FROM traces t JOIN trace_feedback f USING (project_id, trace_id, day, retention_days)")).ShouldBe(3);
    }

    [Fact]
    public async Task Feedback_IsDeletedWithTheTracesOfItsDay()
    {
        var project = await _host.CreateProjectAsync(cancellationToken: Ct);
        await Store.SaveAsync(project, 1, new NewFeedback(Guid.NewGuid(), FeedbackRating.Up, null), Ct);
        await Store.SaveAsync(project, 7, new NewFeedback(Guid.NewGuid(), FeedbackRating.Up, null), Ct);
        await Store.SaveAsync(project, 30, new NewFeedback(Guid.NewGuid(), FeedbackRating.Up, null), Ct);

        _host.Time.Advance(TimeSpan.FromDays(1)); // the first full day after: a one-day trace is still kept
        (await Store.DeleteExpiredAsync(Ct)).ShouldBe(0);
        _host.Time.Advance(TimeSpan.FromDays(1));
        (await Store.DeleteExpiredAsync(Ct)).ShouldBe(1);
        _host.Time.Advance(TimeSpan.FromDays(6));
        (await Store.DeleteExpiredAsync(Ct)).ShouldBe(1);

        (await RowsAsync(project)).ShouldHaveSingleItem().RetentionDays.ShouldBe((short)30);
    }

    [Fact]
    public async Task ADeletedProject_TakesItsFeedback_AndKeepsNoMore()
    {
        var project = await _host.CreateProjectAsync(cancellationToken: Ct);
        await Store.SaveAsync(project, 30, new NewFeedback(Guid.NewGuid(), FeedbackRating.Up, "Kind words"), Ct);

        await using (var delete = DataSource.CreateCommand("DELETE FROM projects WHERE id = @id"))
        {
            delete.Parameters.AddWithValue("id", project);
            await delete.ExecuteNonQueryAsync(Ct);
        }

        // A request that was already past the key check when the project went.
        await Store.SaveAsync(project, 30, new NewFeedback(Guid.NewGuid(), FeedbackRating.Up, null), Ct);

        (await ScalarAsync<long>("SELECT count(*) FROM trace_feedback")).ShouldBe(0);
    }

    private async Task WriteAsync(Guid project, params Guid[] traces) =>
        await _host.Services.GetRequiredService<SpanBatchWriter>().WriteAsync(
            [new IngestEnvelope(IngestEnvelope.CurrentVersion, project, 7, Guid.CreateVersion7(), Now, [.. traces.Select(trace => new IngestSpan(
                trace, 1, null, SpanKind.Agent, "support", Now, Now.AddSeconds(1), SpanStatus.Ok, null,
                null, null, null, null, null, null, null, new IngestTrace("support", null, null, [], null)))])],
            Ct);

    private async Task<List<Row>> RowsAsync(Guid project)
    {
        await using var command = DataSource.CreateCommand(
            "SELECT trace_id, retention_days, day, rating, comment, rated_at FROM trace_feedback WHERE project_id = @project");
        command.Parameters.AddWithValue("project", project);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var rows = new List<Row>();
        while (await reader.ReadAsync(Ct))
        {
            rows.Add(new Row(
                reader.GetGuid(0),
                reader.GetInt16(1),
                reader.GetFieldValue<DateOnly>(2),
                reader.GetInt16(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.GetFieldValue<DateTimeOffset>(5)));
        }

        return rows;
    }

    private async Task<T> ScalarAsync<T>(string sql)
    {
        await using var command = DataSource.CreateCommand(sql);
        return (T)(await command.ExecuteScalarAsync(Ct))!;
    }

    private sealed record Row(Guid Trace, short RetentionDays, DateOnly Day, short Rating, string? Comment, DateTimeOffset RatedAt);
}
