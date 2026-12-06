using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Pulse.Core.Alerts;
using Pulse.Data.Alerts;
using Pulse.IntegrationTests.Infrastructure;

namespace Pulse.IntegrationTests.Data;

public sealed class AlertEvaluatorTests(InfrastructureFixture infrastructure) : IAsyncLifetime
{
    private DataTestHost _host = null!;
    private Guid _project;
    private string _protectedSecret = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private AlertEvaluator Evaluator => _host.Services.GetRequiredService<AlertEvaluator>();

    private NpgsqlDataSource DataSource => _host.Services.GetRequiredService<NpgsqlDataSource>();

    private DateTimeOffset Now => _host.Time.GetUtcNow();

    public async ValueTask InitializeAsync()
    {
        _host = await DataTestHost.CreateAsync(infrastructure, Ct, static services => services.AddPulseAlerts());
        _project = await _host.CreateProjectAsync(cancellationToken: Ct);
        _protectedSecret = _host.Services.GetRequiredService<AlertSecrets>().Protect(WebhookSignature.NewSecret());
    }

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    [Fact]
    public async Task ABreachingRule_FiresOnce_WithAnEventAndOneQueuedWebhook()
    {
        var rule = await AlertRows.CreateRuleAsync(_host, _project, _protectedSecret, cancellationToken: Ct);
        var firedAt = Now;
        await AlertRows.AddRollupAsync(DataSource, _project, AlertRows.MinuteOf(Now), calls: 40, errors: 2, cancellationToken: Ct);

        (await Evaluator.RunAsync(Ct)).ShouldBe(1);
        _host.Time.Advance(AlertRules.EvaluateEvery);
        (await Evaluator.RunAsync(Ct)).ShouldBe(0);

        await using (var state = await ReadRowAsync("SELECT state, state_since, last_value, evaluated_at FROM alert_rules"))
        {
            state.GetString(0).ShouldBe("firing");
            state.GetFieldValue<DateTimeOffset>(1).ShouldBe(firedAt);
            state.GetDouble(2).ShouldBe(5.0);
            state.GetFieldValue<DateTimeOffset>(3).ShouldBe(Now);
        }

        Guid eventId;
        await using (var alertEvent = await ReadRowAsync("SELECT id, rule_id, fired_at, fired_value, resolved_at FROM alert_events"))
        {
            eventId = alertEvent.GetGuid(0);
            alertEvent.GetGuid(1).ShouldBe(rule);
            alertEvent.GetFieldValue<DateTimeOffset>(2).ShouldBe(firedAt);
            alertEvent.GetDouble(3).ShouldBe(5.0);
            alertEvent.IsDBNull(4).ShouldBeTrue();
        }

        (await ScalarAsync<long>("SELECT count(*) FROM alert_events")).ShouldBe(1);
        (await ScalarAsync<long>("SELECT count(*) FROM alert_deliveries")).ShouldBe(1);
        await using var delivery = await ReadRowAsync("SELECT id, event_id, kind, status, attempts, next_attempt_at, body FROM alert_deliveries");
        delivery.GetGuid(1).ShouldBe(eventId);
        (delivery.GetString(2), delivery.GetString(3), delivery.GetInt32(4)).ShouldBe(("firing", "pending", 0));
        delivery.GetFieldValue<DateTimeOffset>(5).ShouldBe(firedAt);

        using var body = JsonDocument.Parse(delivery.GetString(6));
        var root = body.RootElement;
        root.GetProperty("type").GetString().ShouldBe("alert.firing");
        root.GetProperty("deliveryId").GetGuid().ShouldBe(delivery.GetGuid(0));
        root.GetProperty("text").GetString().ShouldBe("Checkout errors is firing in Support bot: error rate above 3% over the last 10 minutes, now 5%.");
        root.GetProperty("rule").GetProperty("id").GetGuid().ShouldBe(rule);
        root.GetProperty("project").GetProperty("id").GetGuid().ShouldBe(_project);
        root.GetProperty("value").GetDouble().ShouldBe(5.0);
    }

    [Fact]
    public async Task AFiringRuleThatRecovers_Resolves_TheEventAndQueuesTheResolvedWebhook()
    {
        await AlertRows.CreateRuleAsync(_host, _project, _protectedSecret, windowMinutes: 5, cancellationToken: Ct);
        var firedAt = Now;
        await AlertRows.AddRollupAsync(DataSource, _project, AlertRows.MinuteOf(Now), calls: 40, errors: 2, cancellationToken: Ct);
        await Evaluator.RunAsync(Ct);

        // Five minutes later the failing minute has left the window, and the new minute is healthy.
        _host.Time.Advance(TimeSpan.FromMinutes(5));
        await AlertRows.AddRollupAsync(DataSource, _project, AlertRows.MinuteOf(Now), calls: 50, errors: 1, cancellationToken: Ct);
        (await Evaluator.RunAsync(Ct)).ShouldBe(1);

        (await ScalarAsync<string>("SELECT state FROM alert_rules")).ShouldBe("ok");
        await using (var alertEvent = await ReadRowAsync("SELECT fired_at, resolved_at, resolved_value FROM alert_events"))
        {
            alertEvent.GetFieldValue<DateTimeOffset>(0).ShouldBe(firedAt);
            alertEvent.GetFieldValue<DateTimeOffset>(1).ShouldBe(Now);
            alertEvent.GetDouble(2).ShouldBe(2.0);
        }

        await using (var resolved = await ReadRowAsync("SELECT body FROM alert_deliveries WHERE kind = 'resolved'"))
        {
            using var body = JsonDocument.Parse(resolved.GetString(0));
            body.RootElement.GetProperty("type").GetString().ShouldBe("alert.resolved");
            body.RootElement.GetProperty("firedAt").GetDateTimeOffset().ShouldBe(firedAt);
            body.RootElement.GetProperty("resolvedAt").GetDateTimeOffset().ShouldBe(Now);
        }

        (await ScalarAsync<long>("SELECT count(*) FROM alert_deliveries")).ShouldBe(2);
    }

    [Fact]
    public async Task AFiringRuleWhoseTrafficStops_Resolves_ForWantOfData()
    {
        await AlertRows.CreateRuleAsync(_host, _project, _protectedSecret, windowMinutes: 5, cancellationToken: Ct);
        await AlertRows.AddRollupAsync(DataSource, _project, AlertRows.MinuteOf(Now), calls: 40, errors: 2, cancellationToken: Ct);
        await Evaluator.RunAsync(Ct);

        _host.Time.Advance(TimeSpan.FromMinutes(5));
        (await Evaluator.RunAsync(Ct)).ShouldBe(1);

        await using (var alertEvent = await ReadRowAsync("SELECT resolved_at, resolved_value FROM alert_events"))
        {
            alertEvent.IsDBNull(0).ShouldBeFalse();
            alertEvent.IsDBNull(1).ShouldBeTrue();
        }

        (await ScalarAsync<bool>("SELECT last_value IS NULL FROM alert_rules")).ShouldBeTrue();
    }

    [Fact]
    public async Task Window_CoversItsMinutesUpToNow_AndNoOtherProject()
    {
        var other = await _host.CreateProjectAsync(cancellationToken: Ct);
        var minute = AlertRows.MinuteOf(Now);
        await AlertRows.AddRollupAsync(DataSource, _project, minute, calls: 10, errors: 1, costUsd: 0.25m, durationMs: 100, cancellationToken: Ct);
        await AlertRows.AddRollupAsync(DataSource, _project, minute.AddMinutes(-4), calls: 10, errors: 3, costUsd: 0.5m, durationMs: 4_000, model: "gpt-4.1-mini", cancellationToken: Ct);
        await AlertRows.AddRollupAsync(DataSource, _project, minute.AddMinutes(-5), calls: 99, errors: 99, costUsd: 9m, cancellationToken: Ct);
        await AlertRows.AddRollupAsync(DataSource, other, minute, calls: 99, errors: 99, costUsd: 9m, cancellationToken: Ct);

        await using var connection = await DataSource.OpenConnectionAsync(Ct);
        var window = await AlertEvaluator.WindowAsync(connection, null, _project, windowMinutes: 5, Now.AddSeconds(42), Ct);

        (window.Calls, window.Errors, window.CostUsd).ShouldBe((20L, 4L, 0.75m));
        window.Value(AlertMetric.ErrorRate).ShouldBe(20.0);
        window.Value(AlertMetric.Cost).ShouldBe(0.75);
        window.Value(AlertMetric.Calls).ShouldBe(20.0);
        window.Histogram.Sum().ShouldBe(20);
        window.Value(AlertMetric.P95Latency)!.Value.ShouldBeGreaterThan(3_000);
    }

    [Fact]
    public async Task AWindowWithNoCalls_IsEmpty()
    {
        await using var connection = await DataSource.OpenConnectionAsync(Ct);

        var window = await AlertEvaluator.WindowAsync(connection, null, _project, windowMinutes: 60, Now, Ct);

        (window.Calls, window.Errors, window.CostUsd).ShouldBe((0L, 0L, 0m));
        window.Histogram.ShouldBeEmpty();
        window.Value(AlertMetric.ErrorRate).ShouldBeNull();
    }

    [Fact]
    public async Task DisabledRules_AndRulesEvaluatedMomentsAgo_AreLeftAlone()
    {
        var disabled = await AlertRows.CreateRuleAsync(_host, _project, _protectedSecret, enabled: false, cancellationToken: Ct);
        var enabled = await AlertRows.CreateRuleAsync(_host, _project, _protectedSecret, metric: "calls", comparison: "below", threshold: 1, cancellationToken: Ct);

        (await Evaluator.RunAsync(Ct)).ShouldBe(1);
        _host.Time.Advance(TimeSpan.FromSeconds(10));
        await Evaluator.RunAsync(Ct);

        (await ScalarAsync<bool>($"SELECT evaluated_at IS NULL FROM alert_rules WHERE id = '{disabled}'")).ShouldBeTrue();
        await using var evaluated = await ReadRowAsync($"SELECT evaluated_at FROM alert_rules WHERE id = '{enabled}'");
        evaluated.GetFieldValue<DateTimeOffset>(0).ShouldBe(DataTestHost.DefaultNow);
    }

    [Fact]
    public async Task ARuleAnotherWorkerHolds_IsSkipped_NotWaitedFor()
    {
        var held = await AlertRows.CreateRuleAsync(_host, _project, _protectedSecret, metric: "calls", comparison: "below", threshold: 1, cancellationToken: Ct);
        var free = await AlertRows.CreateRuleAsync(_host, _project, _protectedSecret, metric: "calls", comparison: "below", threshold: 1, cancellationToken: Ct);

        await using var otherWorker = await DataSource.OpenConnectionAsync(Ct);
        await using var transaction = await otherWorker.BeginTransactionAsync(Ct);
        await using (var lockRule = new NpgsqlCommand($"SELECT 1 FROM alert_rules WHERE id = '{held}' FOR UPDATE", otherWorker, transaction))
        {
            await lockRule.ExecuteScalarAsync(Ct);
        }

        (await Evaluator.RunAsync(Ct)).ShouldBe(1);

        (await ScalarAsync<string>($"SELECT state FROM alert_rules WHERE id = '{free}'")).ShouldBe("firing");
        (await ScalarAsync<string>($"SELECT state FROM alert_rules WHERE id = '{held}'")).ShouldBe("ok");
        await transaction.RollbackAsync(Ct);
    }

    [Fact]
    public async Task ARuleTheDatabaseRefusesToSave_DoesNotHoldUpTheOthers()
    {
        var broken = await AlertRows.CreateRuleAsync(_host, _project, _protectedSecret, metric: "calls", comparison: "below", threshold: 1, cancellationToken: Ct);
        var healthy = await AlertRows.CreateRuleAsync(_host, _project, _protectedSecret, metric: "calls", comparison: "below", threshold: 1, cancellationToken: Ct);

        // An open event the rule's state does not know about: firing it again breaks the one-open-event index.
        await using (var stray = DataSource.CreateCommand(
            "INSERT INTO alert_events (id, rule_id, project_id, fired_at, fired_value) VALUES (@id, @rule, @project, @at, 0)"))
        {
            stray.Parameters.AddWithValue("id", Guid.CreateVersion7());
            stray.Parameters.AddWithValue("rule", broken);
            stray.Parameters.AddWithValue("project", _project);
            stray.Parameters.AddWithValue("at", Now.AddHours(-1));
            await stray.ExecuteNonQueryAsync(Ct);
        }

        (await Evaluator.RunAsync(Ct)).ShouldBe(1);

        (await ScalarAsync<string>($"SELECT state FROM alert_rules WHERE id = '{healthy}'")).ShouldBe("firing");
        (await ScalarAsync<bool>($"SELECT state = 'ok' AND evaluated_at IS NULL FROM alert_rules WHERE id = '{broken}'")).ShouldBeTrue();
        (await ScalarAsync<long>($"SELECT count(*) FROM alert_deliveries WHERE rule_id = '{broken}'")).ShouldBe(0);
        (await ScalarAsync<long>($"SELECT count(*) FROM alert_deliveries WHERE rule_id = '{healthy}'")).ShouldBe(1);
    }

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
