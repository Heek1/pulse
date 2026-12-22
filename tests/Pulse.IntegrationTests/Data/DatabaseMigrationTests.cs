using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Pulse.Data;
using Pulse.Data.Partitions;
using Pulse.Data.Seed;
using Pulse.IntegrationTests.Infrastructure;

namespace Pulse.IntegrationTests.Data;

public sealed class DatabaseMigrationTests(InfrastructureFixture infrastructure) : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);

    private readonly FakeTimeProvider _time = new(Now);
    private TestDatabase _database = null!;
    private ServiceProvider _services = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private NpgsqlDataSource DataSource => _services.GetRequiredService<NpgsqlDataSource>();

    public async ValueTask InitializeAsync()
    {
        _database = await TestDatabase.CreateAsync(infrastructure);
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Postgres"] = _database.ConnectionString,
                ["ConnectionStrings:Redis"] = infrastructure.RedisConnectionString,
            })
            .Build();

        _services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IConfiguration>(configuration)
            .AddSingleton<TimeProvider>(_time)
            .AddPulseData("pulse-test")
            .BuildServiceProvider();
    }

    public async ValueTask DisposeAsync()
    {
        await _services.DisposeAsync();
        await _database.DisposeAsync();
    }

    [Fact]
    public async Task Migrate_CreatesConfigurationAndTelemetryTables()
    {
        await MigrateAsync();

        var tables = await QueryListAsync(
            "SELECT table_name FROM information_schema.tables WHERE table_schema = 'public' AND table_name !~ '_r[0-9]'");

        string[] expected =
        [
            "organizations", "users", "memberships", "projects", "api_keys", "model_prices", "audit_entries", "audit_heads", "budgets",
            "traces", "spans", "rollups_minute", "privacy_rollups_hour", "prompt_rollups_hour", "evaluators", "eval_results",
            "trace_feedback",
        ];
        expected.ShouldBeSubsetOf(tables);
    }

    [Fact]
    public async Task Migrate_BuildsTheRetentionAndDailyPartitionTree()
    {
        await MigrateAsync();

        foreach (var table in PartitionManager.Tables)
        {
            (await ChildrenAsync(table)).ShouldBe([$"{table}_r1", $"{table}_r30", $"{table}_r7", $"{table}_r90"], ignoreOrder: true);
            (await ChildrenAsync($"{table}_r30")).ShouldBe(
                [$"{table}_r30_20261201", $"{table}_r30_20261202", $"{table}_r30_20261203", $"{table}_r30_20261204"],
                ignoreOrder: true);
        }
    }

    [Fact]
    public async Task Migrate_LoadsTheBundledModelPrices()
    {
        await MigrateAsync();

        (await ScalarAsync<long>("SELECT count(*) FROM model_prices")).ShouldBe(ModelPriceSeeder.Load().Count);
        (await ScalarAsync<decimal>(
            "SELECT input_per_mtok FROM model_prices WHERE provider = 'anthropic' AND model = 'claude-opus-5-5'")).ShouldBe(4.00m);
    }

    [Fact]
    public async Task Migrate_IsIdempotent()
    {
        await MigrateAsync();
        var partitions = await ScalarAsync<long>("SELECT count(*) FROM pg_inherits");

        await MigrateAsync();

        (await ScalarAsync<long>("SELECT count(*) FROM pg_inherits")).ShouldBe(partitions);
        (await ScalarAsync<long>("SELECT count(*) FROM model_prices")).ShouldBe(ModelPriceSeeder.Load().Count);
        await using var scope = _services.CreateAsyncScope();
        var migrations = scope.ServiceProvider.GetRequiredService<PulseDbContext>().Database.GetMigrations().Count();
        (await ScalarAsync<long>("SELECT count(*) FROM __ef_migrations_history")).ShouldBe(migrations);
    }

    [Fact]
    public async Task Maintenance_DropsOnlyThePartitionsTheirRetentionNoLongerKeeps()
    {
        await MigrateAsync();
        _time.Advance(TimeSpan.FromDays(10)); // today = 2026-12-12

        var changes = await _services.GetRequiredService<PartitionManager>().MaintainAsync(Ct);

        // 1- and 7-day classes lose 2026-12-01..04 in both tables; 30/90-day classes keep them.
        changes.Dropped.ShouldBe(16);
        (await ExistsAsync("spans_r1_20261204")).ShouldBeFalse();
        (await ExistsAsync("spans_r7_20261201")).ShouldBeFalse();
        (await ExistsAsync("spans_r30_20261201")).ShouldBeTrue();
        (await ExistsAsync("traces_r90_20261201")).ShouldBeTrue();

        // ...and the partitions around the new today exist.
        (await ExistsAsync("spans_r7_20261214")).ShouldBeTrue();
        (await ExistsAsync("spans_r1_20261211")).ShouldBeTrue();
    }

    [Fact]
    public async Task Maintenance_SkipsWhileAnotherInstanceHoldsTheLock()
    {
        await MigrateAsync();
        await using var other = new NpgsqlConnection(_database.ConnectionString);
        await other.OpenAsync(Ct);
        await using (var lockCommand = new NpgsqlCommand($"SELECT pg_advisory_lock({PartitionManager.AdvisoryLockKey})", other))
        {
            await lockCommand.ExecuteNonQueryAsync(Ct);
        }

        var changes = await _services.GetRequiredService<PartitionManager>().MaintainAsync(Ct);

        changes.WasSkipped.ShouldBeTrue();
    }

    [Theory]
    [InlineData(7, "2026-12-02", "spans_r7_20261202")]
    [InlineData(90, "2026-12-03", "spans_r90_20261203")]
    public async Task Spans_RouteToTheirRetentionAndDayPartition(short retention, string day, string expected)
    {
        await MigrateAsync();

        await InsertSpanAsync(retention, DateOnly.Parse(day, CultureInfo.InvariantCulture), spanId: 1);

        (await ScalarAsync<string>("SELECT tableoid::regclass::text FROM spans")).ShouldBe(expected);
    }

    [Fact]
    public async Task Spans_WithoutAPartitionForTheirDay_AreRejected()
    {
        await MigrateAsync();

        var exception = await Should.ThrowAsync<PostgresException>(() => InsertSpanAsync(30, new DateOnly(2027, 6, 1), spanId: 1));

        exception.SqlState.ShouldBe(PostgresErrorCodes.CheckViolation);
    }

    [Fact]
    public async Task Spans_AreIdempotentOnTheirKey()
    {
        await MigrateAsync();
        var day = new DateOnly(2026, 12, 2);

        await InsertSpanAsync(30, day, spanId: 42);
        await InsertSpanAsync(30, day, spanId: 42);
        await InsertSpanAsync(30, day, spanId: 43);

        (await ScalarAsync<long>("SELECT count(*) FROM spans")).ShouldBe(2);
    }

    [Fact]
    public async Task MergeHistograms_AddsElementWiseAndPadsTheShorterArray()
    {
        await MigrateAsync();

        (await ScalarAsync<int[]>("SELECT pulse_merge_histograms('{1,2,3}'::int[], '{10,20}'::int[])")).ShouldBe([11, 22, 3]);
        (await ScalarAsync<int[]>("SELECT pulse_merge_histograms('{}'::int[], '{}'::int[])")).ShouldBeEmpty();
    }

    [Fact]
    public async Task Projects_RejectRetentionOutsideTheAllowedClasses()
    {
        await MigrateAsync();
        var organization = Guid.CreateVersion7();
        await ExecuteAsync("INSERT INTO organizations (id, name) VALUES (@id, 'Acme')", ("id", organization));

        var exception = await Should.ThrowAsync<PostgresException>(() => ExecuteAsync(
            "INSERT INTO projects (id, organization_id, name, slug, retention_days) VALUES (@id, @org, 'Shop', 'shop', 14)",
            ("id", Guid.CreateVersion7()),
            ("org", organization)));

        exception.SqlState.ShouldBe(PostgresErrorCodes.CheckViolation);
        exception.ConstraintName.ShouldBe("ck_projects_retention_days");
    }

    private async Task MigrateAsync()
    {
        await using var scope = _services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<DatabaseMigrator>().MigrateAsync(Ct);
    }

    private Task InsertSpanAsync(short retention, DateOnly day, long spanId) => ExecuteAsync(
        """
        INSERT INTO spans (project_id, retention_days, day, trace_id, span_id, kind, name, started_at, ended_at, duration_ms, status)
        VALUES (@project, @retention, @day, @trace, @span, 0, 'chat', now(), now(), 12.5, 0)
        ON CONFLICT DO NOTHING
        """,
        ("project", Guid.Parse("0193a5a0-0000-7000-8000-000000000001")),
        ("retention", retention),
        ("day", day),
        ("trace", Guid.Parse("4bf92f35-77b3-4da6-a3ce-929d0e0e4736")),
        ("span", spanId));

    private async Task ExecuteAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var command = DataSource.CreateCommand(sql);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        await command.ExecuteNonQueryAsync(Ct);
    }

    private async Task<T> ScalarAsync<T>(string sql)
    {
        await using var command = DataSource.CreateCommand(sql);
        return (T)(await command.ExecuteScalarAsync(Ct))!;
    }

    private async Task<List<string>> QueryListAsync(string sql)
    {
        await using var command = DataSource.CreateCommand(sql);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var values = new List<string>();
        while (await reader.ReadAsync(Ct))
        {
            values.Add(reader.GetString(0));
        }

        return values;
    }

    private Task<List<string>> ChildrenAsync(string parent) => QueryListAsync(
        $"SELECT c.relname FROM pg_inherits i JOIN pg_class c ON c.oid = i.inhrelid JOIN pg_class p ON p.oid = i.inhparent WHERE p.relname = '{parent}'");

    private async Task<bool> ExistsAsync(string table) =>
        await ScalarAsync<bool>($"SELECT to_regclass('\"{table}\"') IS NOT NULL");
}
