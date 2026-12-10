using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Pulse.Core.Ingest;
using Pulse.Data.Ingest;
using Pulse.IntegrationTests.Infrastructure;

namespace Pulse.IntegrationTests.Data;

/// <summary>
/// Dead letters belong to a project, are kept once, follow its retention, stop at
/// a thousand and go with the project (docs/decisions/0041).
/// </summary>
public sealed class DeadLetterStoreTests(InfrastructureFixture infrastructure) : IAsyncLifetime
{
    private DataTestHost _host = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private DeadLetterStore Store => _host.Services.GetRequiredService<DeadLetterStore>();

    private NpgsqlDataSource DataSource => _host.Services.GetRequiredService<NpgsqlDataSource>();

    private DateTimeOffset Now => _host.Time.GetUtcNow();

    public async ValueTask InitializeAsync() => _host = await DataTestHost.CreateAsync(infrastructure, Ct);

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    [Fact]
    public async Task AnEntry_IsKeptOnce_UnderItsProject_ForItsRetention()
    {
        var project = await _host.CreateProjectAsync(retentionDays: 1, cancellationToken: Ct);
        var entry = Entry("1765000000000-0", project, retentionDays: 1);

        (await Store.AddAsync(entry, Ct)).ShouldBe(DeadLetterOutcome.Stored);
        (await Store.AddAsync(entry, Ct)).ShouldBe(DeadLetterOutcome.AlreadyStored);

        (await CountAsync("dead_letters")).ShouldBe(1);
        (await ScalarAsync<DateTimeOffset>("SELECT expires_at FROM dead_letters")).ShouldBe(Now.AddDays(1));

        _host.Time.Advance(TimeSpan.FromHours(23));
        (await Store.DeleteExpiredAsync(Ct)).ShouldBe(0);
        _host.Time.Advance(TimeSpan.FromHours(1));
        (await Store.DeleteExpiredAsync(Ct)).ShouldBe(1);
        (await CountAsync("dead_letters")).ShouldBe(0);
    }

    [Fact]
    public async Task AnUnreadableEntry_TakesTheProjectsRetention_AndAFailureTimeInsteadOfItsReceipt()
    {
        var project = await _host.CreateProjectAsync(retentionDays: 1, cancellationToken: Ct);

        (await Store.AddAsync(new DeadLetterEntry("2-0", project, "Unreadable envelope", 0, Encoding.UTF8.GetBytes("not json")), Ct))
            .ShouldBe(DeadLetterOutcome.Stored);

        (await ScalarAsync<DateTimeOffset>("SELECT expires_at FROM dead_letters")).ShouldBe(Now.AddDays(1));
        (await ScalarAsync<bool>("SELECT received_at IS NULL AND spans = 0 AND span_names = '{}' FROM dead_letters")).ShouldBeTrue();
    }

    [Fact]
    public async Task WithoutAProject_NothingIsKept()
    {
        (await Store.AddAsync(Entry("3-0", Guid.CreateVersion7()), Ct)).ShouldBe(DeadLetterOutcome.NoProject); // deleted or never existed
        (await Store.AddAsync(new DeadLetterEntry("4-0", null, "Unreadable envelope", 0, Encoding.UTF8.GetBytes("{}")), Ct))
            .ShouldBe(DeadLetterOutcome.NoProject);

        (await CountAsync("dead_letters")).ShouldBe(0);
    }

    [Fact]
    public async Task AfterAThousand_TheRestAreOnlyCounted_UntilTheCountIsAWeekOld()
    {
        var project = await _host.CreateProjectAsync(cancellationToken: Ct);
        await using (var seed = DataSource.CreateCommand("""
            INSERT INTO dead_letters (id, project_id, entry_id, error, failures, body, spans, traces, span_names, failed_at, expires_at)
            SELECT gen_random_uuid(), @project, 'seed-' || n, 'e', 0, '\x'::bytea, 0, 0, '{}', @now, @expires
            FROM generate_series(1, 1000) AS n
            """))
        {
            seed.Parameters.AddWithValue("project", project);
            seed.Parameters.AddWithValue("now", Now);
            seed.Parameters.AddWithValue("expires", Now.AddDays(30));
            await seed.ExecuteNonQueryAsync(Ct);
        }

        var first = Now;
        (await Store.AddAsync(Entry("over-1", project), Ct)).ShouldBe(DeadLetterOutcome.OverLimit);
        _host.Time.Advance(TimeSpan.FromMinutes(5));
        (await Store.AddAsync(Entry("over-2", project), Ct)).ShouldBe(DeadLetterOutcome.OverLimit);

        (await CountAsync("dead_letters")).ShouldBe(DeadLetters.MaxPerProject);
        (await ScalarAsync<long>("SELECT count FROM dead_letter_overflow")).ShouldBe(2);
        (await ScalarAsync<DateTimeOffset>("SELECT first_at FROM dead_letter_overflow")).ShouldBe(first);
        (await ScalarAsync<DateTimeOffset>("SELECT last_at FROM dead_letter_overflow")).ShouldBe(Now);

        _host.Time.Advance(DeadLetters.MaxKeep);
        await Store.DeleteExpiredAsync(Ct);
        (await CountAsync("dead_letter_overflow")).ShouldBe(0);
        (await CountAsync("dead_letters")).ShouldBe(DeadLetters.MaxPerProject); // these expire later
    }

    [Fact]
    public async Task DeletingTheProject_DeletesItsDeadLetters_AndTheirCount()
    {
        var project = await _host.CreateProjectAsync(cancellationToken: Ct);
        var other = await _host.CreateProjectAsync(cancellationToken: Ct);
        await Store.AddAsync(Entry("5-0", project), Ct);
        await Store.AddAsync(Entry("6-0", other), Ct);
        await using (var count = DataSource.CreateCommand("INSERT INTO dead_letter_overflow (project_id, count, first_at, last_at) VALUES (@project, 3, @now, @now)"))
        {
            count.Parameters.AddWithValue("project", project);
            count.Parameters.AddWithValue("now", Now);
            await count.ExecuteNonQueryAsync(Ct);
        }

        await using (var delete = DataSource.CreateCommand("DELETE FROM projects WHERE id = @project"))
        {
            delete.Parameters.AddWithValue("project", project);
            await delete.ExecuteNonQueryAsync(Ct);
        }

        (await ScalarAsync<Guid>("SELECT project_id FROM dead_letters")).ShouldBe(other);
        (await CountAsync("dead_letter_overflow")).ShouldBe(0);
    }

    private DeadLetterEntry Entry(string entryId, Guid project, short retentionDays = 30)
    {
        var span = new IngestSpan(
            Guid.CreateVersion7(), 1, null, SpanKind.Llm, "chat", Now.AddSeconds(-2), Now.AddSeconds(-1), SpanStatus.Ok, null,
            "openai", "gpt-4.1", 10, 5, null, null, null, null);
        var body = JsonSerializer.SerializeToUtf8Bytes(
            new IngestEnvelope(IngestEnvelope.CurrentVersion, project, retentionDays, Guid.CreateVersion7(), Now, [span]), IngestJson.Envelope);
        return new DeadLetterEntry(entryId, project, "InvalidOperationException: bad data", 3, body);
    }

    private async Task<long> CountAsync(string table) => await ScalarAsync<long>($"SELECT count(*) FROM {table}");

    private async Task<T> ScalarAsync<T>(string sql)
    {
        await using var command = DataSource.CreateCommand(sql);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        (await reader.ReadAsync(Ct)).ShouldBeTrue();
        return reader.GetFieldValue<T>(0);
    }
}
