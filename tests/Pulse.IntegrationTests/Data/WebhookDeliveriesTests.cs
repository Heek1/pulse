using System.Net;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Pulse.Core.Alerts;
using Pulse.Data.Alerts;
using Pulse.IntegrationTests.Infrastructure;

namespace Pulse.IntegrationTests.Data;

public sealed class WebhookDeliveriesTests(InfrastructureFixture infrastructure) : IAsyncLifetime
{
    private const string Secret = "pulse_whsec_integration-test-secret";

    private static readonly WebhookAddressPolicy Loopback = WebhookAddressPolicy.FromNetworks(["127.0.0.0/8"]);

    private DataTestHost _host = null!;
    private WebhookReceiver _receiver = null!;
    private Guid _project;
    private Guid _rule;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private NpgsqlDataSource DataSource => _host.Services.GetRequiredService<NpgsqlDataSource>();

    private AlertSecrets Secrets => _host.Services.GetRequiredService<AlertSecrets>();

    private DateTimeOffset Now => _host.Time.GetUtcNow();

    public async ValueTask InitializeAsync()
    {
        _host = await DataTestHost.CreateAsync(infrastructure, Ct, static services => services.AddPulseAlerts());
        _receiver = await WebhookReceiver.StartAsync();
        _project = await _host.CreateProjectAsync(cancellationToken: Ct);
        _rule = await AlertRows.CreateRuleAsync(_host, _project, Secrets.Protect(Secret), webhookUrl: _receiver.Url(), cancellationToken: Ct);
    }

    public async ValueTask DisposeAsync()
    {
        await _receiver.DisposeAsync();
        await _host.DisposeAsync();
    }

    [Fact]
    public async Task ADueDelivery_IsPostedOnce_SignedOverItsExactBody()
    {
        var delivery = await QueueAsync();

        (await Deliveries(Loopback).RunAsync(Ct)).ShouldBe(1);
        (await Deliveries(Loopback).RunAsync(Ct)).ShouldBe(0);

        var received = _receiver.Received.ShouldHaveSingleItem();
        received.Path.ShouldBe(WebhookReceiver.HookPath);
        received.Headers["Content-Type"].ShouldBe("application/json; charset=utf-8");
        received.Headers["User-Agent"].ShouldBe(WebhookSender.UserAgent);
        received.Headers[WebhookSignature.DeliveryHeader].ShouldBe(delivery.ToString());
        received.Headers[WebhookSignature.EventHeader].ShouldBe("alert.test");
        received.Headers[WebhookSignature.SignatureHeader].ShouldStartWith($"t={Now.ToUnixTimeSeconds()},v1=");
        WebhookSignature.Verify(received.Headers[WebhookSignature.SignatureHeader], Secret, received.Body, Now).ShouldBeTrue();
        WebhookSignature.Verify(received.Headers[WebhookSignature.SignatureHeader], "pulse_whsec_another", received.Body, Now).ShouldBeFalse();
        Encoding.UTF8.GetString(received.Body).ShouldContain("\"type\":\"alert.test\"");

        var row = await ReadAsync(delivery);
        row.ShouldBe(new DeliveryRow("delivered", 1, null, 200, null));
    }

    [Fact]
    public async Task AReceiverError_IsRetriedOnTheSchedule_ThenGivenUp()
    {
        _receiver.Status = HttpStatusCode.InternalServerError;
        var delivery = await QueueAsync();
        var sender = Deliveries(Loopback);

        await sender.RunAsync(Ct);
        (await ReadAsync(delivery)).ShouldBe(new DeliveryRow("pending", 1, Now + TimeSpan.FromSeconds(30), 500, "http_status"));

        // Not due yet: nothing is sent.
        _host.Time.Advance(TimeSpan.FromSeconds(29));
        (await sender.RunAsync(Ct)).ShouldBe(0);

        foreach (var delay in WebhookDeliveries.RetryDelays)
        {
            _host.Time.Advance(delay);
            (await sender.RunAsync(Ct)).ShouldBe(1);
        }

        _receiver.Received.Count.ShouldBe(WebhookDeliveries.MaxAttempts);
        (await ReadAsync(delivery)).ShouldBe(new DeliveryRow("failed", 6, null, 500, "http_status"));
        _host.Time.Advance(TimeSpan.FromDays(1));
        (await sender.RunAsync(Ct)).ShouldBe(0);
    }

    [Fact]
    public async Task ARedirect_IsAFailure_AndIsNotFollowed()
    {
        _receiver.Status = HttpStatusCode.Found;
        var delivery = await QueueAsync();

        await Deliveries(Loopback).RunAsync(Ct);

        _receiver.Received.ShouldHaveSingleItem().Path.ShouldBe(WebhookReceiver.HookPath);
        (await ReadAsync(delivery)).Error.ShouldBe("redirect");
    }

    [Fact]
    public async Task ANameThatResolvesToLoopback_IsRefusedBeforeConnecting()
    {
        await SetUrlAsync(_receiver.Url("hooks.example.com"));
        var delivery = await QueueAsync();

        await Deliveries(WebhookAddressPolicy.Default, ResolveToLoopback).RunAsync(Ct);

        _receiver.Received.ShouldBeEmpty();
        (await ReadAsync(delivery)).ShouldBe(new DeliveryRow("pending", 1, Now + TimeSpan.FromSeconds(30), null, "blocked_address"));
    }

    [Fact]
    public async Task ANameThatResolvesToAnAllowedAddress_IsReachedAtThatAddress()
    {
        await SetUrlAsync(_receiver.Url("hooks.example.com"));
        var delivery = await QueueAsync();

        await Deliveries(Loopback, ResolveToLoopback).RunAsync(Ct);

        _receiver.Received.ShouldHaveSingleItem().Headers["Host"].ShouldBe($"hooks.example.com:{_receiver.Port}");
        (await ReadAsync(delivery)).Status.ShouldBe("delivered");
    }

    [Fact]
    public async Task ALoopbackAddressInTheUrl_IsRefusedByTheDefaultPolicy()
    {
        var delivery = await QueueAsync();

        await Deliveries(WebhookAddressPolicy.Default).RunAsync(Ct);

        _receiver.Received.ShouldBeEmpty();
        (await ReadAsync(delivery)).Error.ShouldBe("invalid_url");
    }

    [Fact]
    public async Task ASecretThatCannotBeRead_FailsWithoutSending()
    {
        await using (var command = DataSource.CreateCommand("UPDATE alert_rules SET secret_protected = 'not-protected-by-this-key-ring'"))
        {
            await command.ExecuteNonQueryAsync(Ct);
        }

        var delivery = await QueueAsync();

        await Deliveries(Loopback).RunAsync(Ct);

        _receiver.Received.ShouldBeEmpty();
        (await ReadAsync(delivery)).Error.ShouldBe("secret");
    }

    [Fact]
    public async Task ADeliveryAnotherWorkerHolds_IsSkipped()
    {
        var held = await QueueAsync();
        await using var otherWorker = await DataSource.OpenConnectionAsync(Ct);
        await using var transaction = await otherWorker.BeginTransactionAsync(Ct);
        await using (var lockRow = new NpgsqlCommand($"SELECT 1 FROM alert_deliveries WHERE id = '{held}' FOR UPDATE", otherWorker, transaction))
        {
            await lockRow.ExecuteScalarAsync(Ct);
        }

        (await Deliveries(Loopback).RunAsync(Ct)).ShouldBe(0);

        await transaction.RollbackAsync(Ct);
        _receiver.Received.ShouldBeEmpty();
    }

    [Fact]
    public void RetryDelays_AreTheDocumentedSchedule()
    {
        var start = DataTestHost.DefaultNow;
        WebhookDeliveries.NextAttempt(1, start).ShouldBe(start.AddSeconds(30));
        WebhookDeliveries.NextAttempt(2, start).ShouldBe(start.AddMinutes(2));
        WebhookDeliveries.NextAttempt(3, start).ShouldBe(start.AddMinutes(10));
        WebhookDeliveries.NextAttempt(4, start).ShouldBe(start.AddMinutes(30));
        WebhookDeliveries.NextAttempt(5, start).ShouldBe(start.AddHours(2));
        WebhookDeliveries.NextAttempt(6, start).ShouldBeNull();
    }

    private static Task<IPAddress[]> ResolveToLoopback(string host, CancellationToken cancellationToken) =>
        Task.FromResult(new[] { IPAddress.Loopback });

    /// <summary>The outbox with a sender that trusts only the receiver's certificate.</summary>
    private WebhookDeliveries Deliveries(
        WebhookAddressPolicy policy,
        Func<string, CancellationToken, Task<IPAddress[]>>? resolve = null)
    {
        var handler = WebhookSender.CreateHandler(policy, resolve ?? ((host, token) => Dns.GetHostAddressesAsync(host, token)));
        handler.SslOptions.RemoteCertificateValidationCallback = (_, certificate, _, _) => _receiver.Accepts(certificate);
        var sender = new WebhookSender(policy, _host.Time, handler);
        return new WebhookDeliveries(DataSource, sender, Secrets, _host.Time, NullLogger<WebhookDeliveries>.Instance);
    }

    private async Task<Guid> QueueAsync()
    {
        var id = Guid.CreateVersion7(Now);
        var payload = AlertPayloads.Create(
            AlertDeliveryKind.Test,
            id,
            Now,
            new AlertPayloadProject(_project, "Support bot"),
            new AlertPayloadRule(_rule, AlertRows.Name, "error_rate", "above", 3, 10),
            null,
            null,
            null);
        await using var connection = await DataSource.OpenConnectionAsync(Ct);
        await WebhookDeliveries.InsertAsync(
            connection, null, id, _rule, _project, null, AlertDeliveryKind.Test, Encoding.UTF8.GetString(AlertPayloads.Serialize(payload)), Now, Ct);
        return id;
    }

    private async Task SetUrlAsync(string url)
    {
        await using var command = DataSource.CreateCommand("UPDATE alert_rules SET webhook_url = @url");
        command.Parameters.AddWithValue("url", url);
        await command.ExecuteNonQueryAsync(Ct);
    }

    private sealed record DeliveryRow(string Status, int Attempts, DateTimeOffset? NextAttemptAt, int? StatusCode, string? Error);

    private async Task<DeliveryRow> ReadAsync(Guid id)
    {
        await using var command = DataSource.CreateCommand(
            "SELECT status, attempts, next_attempt_at, last_status_code, last_error FROM alert_deliveries WHERE id = @id");
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        (await reader.ReadAsync(Ct)).ShouldBeTrue();
        return new DeliveryRow(
            reader.GetString(0),
            reader.GetInt32(1),
            reader.IsDBNull(2) ? null : reader.GetFieldValue<DateTimeOffset>(2),
            reader.IsDBNull(3) ? null : reader.GetInt32(3),
            reader.IsDBNull(4) ? null : reader.GetString(4));
    }
}
