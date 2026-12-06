extern alias api;

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Pulse.Core.Ingest;
using Pulse.Core.Live;
using Pulse.Data.Live;
using Pulse.Data.Redis;
using Pulse.IntegrationTests.Infrastructure;
using StackExchange.Redis;
using LiveConnections = api::Pulse.Api.Live.LiveConnections;
using LiveForwarder = api::Pulse.Api.Live.LiveForwarder;

namespace Pulse.IntegrationTests.Api;

/// <summary>
/// The live hub (decision 0027): members watching a project hear which traces
/// got new spans; nobody else does, and other sites cannot open the stream.
/// </summary>
public sealed class LiveHubTests(InfrastructureFixture infrastructure) : IAsyncLifetime
{
    private const string Session = "pulse-session";

    private readonly List<HubConnection> _connections = [];
    private TestDatabase _database = null!;
    private DashboardHost _host = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _database = await TestDatabase.CreateAsync(infrastructure);
        _host = await DashboardHost.StartAsync(infrastructure, _database, Ct);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var connection in _connections)
        {
            await connection.DisposeAsync();
        }

        await _host.DisposeAsync();
        await _database.DisposeAsync();
    }

    [Fact]
    public async Task AMember_HearsWhichTracesGotNewSpans_InTheProjectsTheyWatch()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (organizationId, projectId) = await octocat.PersonalAsync(Ct);
        var other = await CreateProjectAsync(octocat, organizationId, "Other");
        var live = await ConnectAsync(octocat);
        await live.Connection.InvokeAsync("Watch", projectId, Ct);

        var trace = Guid.NewGuid();
        await PublishAsync(Increment(other, Guid.NewGuid(), spans: 1, errors: 0)); // not watched
        await PublishAsync(Increment(projectId, trace, spans: 3, errors: 1), Increment(projectId, Guid.NewGuid(), spans: 1, errors: 0));

        var update = await NextAsync(live.Updates);
        update.ProjectId.ShouldBe(projectId);
        update.Traces.Count.ShouldBe(2);
        update.Traces.ShouldContain(t => t.TraceId == TraceIds.FormatTraceId(trace) && t.Spans == 3 && t.Errors == 1);
        await ShouldStayQuietAsync(live.Updates);

        // Unwatched, the project goes quiet; the newly watched one speaks.
        await live.Connection.InvokeAsync("Unwatch", projectId, Ct);
        await live.Connection.InvokeAsync("Watch", other, Ct);
        await PublishAsync(Increment(projectId, Guid.NewGuid(), spans: 1, errors: 0));
        await PublishAsync(Increment(other, Guid.NewGuid(), spans: 1, errors: 0));
        (await NextAsync(live.Updates)).ProjectId.ShouldBe(other);
        await ShouldStayQuietAsync(live.Updates);
    }

    [Fact]
    public async Task UpdatesArrivingTogether_AreSentAsOne()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);
        var live = await ConnectAsync(octocat);
        await live.Connection.InvokeAsync("Watch", projectId, Ct);

        var trace = Guid.NewGuid();
        await PublishAsync(Increment(projectId, trace, spans: 1, errors: 0));
        await PublishAsync(Increment(projectId, trace, spans: 2, errors: 1));
        await Task.Delay(TimeSpan.FromMilliseconds(500), Ct); // both reach the forwarder before it flushes

        var update = await NextAsync(live.Updates);
        update.Traces.ShouldHaveSingleItem().ShouldSatisfyAllConditions(
            t => t.Spans.ShouldBe(3),
            t => t.Errors.ShouldBe(1));
    }

    [Fact]
    public async Task AProjectOfAnotherOrganisation_CannotBeWatched()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);
        var mona = await _host.SignInAsync(2, "mona", Ct);
        var live = await ConnectAsync(mona);

        var foreign = await Should.ThrowAsync<HubException>(() => live.Connection.InvokeAsync("Watch", projectId, Ct));
        var missing = await Should.ThrowAsync<HubException>(() => live.Connection.InvokeAsync("Watch", Guid.NewGuid(), Ct));

        foreign.Message.ShouldEndWith("Project not found.");
        missing.Message.ShouldBe(foreign.Message); // the same answer, so ids reveal nothing
    }

    [Fact]
    public async Task AConnection_WatchesAtMostFourProjects()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (organizationId, projectId) = await octocat.PersonalAsync(Ct);
        var live = await ConnectAsync(octocat);
        await live.Connection.InvokeAsync("Watch", projectId, Ct);
        for (var i = 1; i < LiveConnections.MaxWatches; i++)
        {
            await live.Connection.InvokeAsync("Watch", await CreateProjectAsync(octocat, organizationId, $"Project {i}"), Ct);
        }

        await live.Connection.InvokeAsync("Watch", projectId, Ct); // watching again is not another watch
        var fifth = await CreateProjectAsync(octocat, organizationId, "Fifth");
        var refused = await Should.ThrowAsync<HubException>(() => live.Connection.InvokeAsync("Watch", fifth, Ct));
        refused.Message.ShouldContain("at most 4 projects");
    }

    [Fact]
    public async Task AUser_HoldsAtMostEightConnections()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        for (var i = 0; i < LiveConnections.MaxPerUser; i++)
        {
            await ConnectAsync(octocat);
        }

        var ninth = await ConnectAsync(octocat);
        var closed = await ninth.Closed.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        closed.ShouldNotBeNull().Message.ShouldContain("At most 8 live connections");
        _connections.Count(c => c.State == HubConnectionState.Connected).ShouldBe(LiveConnections.MaxPerUser);
    }

    [Fact]
    public async Task AConnection_IsClosedAfterTenMinutes_SoItsAccessIsCheckedAgain()
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);
        var (_, projectId) = await octocat.PersonalAsync(Ct);
        var live = await ConnectAsync(octocat);

        // The handshake finishes before the server has run OnConnectedAsync, which starts the clock;
        // a call is only answered after it, so the connection is registered by the time this returns.
        await live.Connection.InvokeAsync("Watch", projectId, Ct);

        _host.Time.Advance(LiveConnections.Lifetime - TimeSpan.FromSeconds(1));
        await Task.Delay(TimeSpan.FromMilliseconds(200), Ct);
        live.Connection.State.ShouldBe(HubConnectionState.Connected);

        _host.Time.Advance(TimeSpan.FromSeconds(1));
        await live.Closed.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        live.Connection.State.ShouldBe(HubConnectionState.Disconnected);
    }

    [Fact]
    public async Task WithoutASession_TheHubRefusesToNegotiate()
    {
        using var response = await _host.Browser().SendAsync(HttpMethod.Post, "/hubs/live/negotiate?negotiateVersion=1", configure: null, Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Theory]
    [InlineData("https://evil.example", null)]
    [InlineData("http://localhost:3001", null)]
    [InlineData("null", null)]
    [InlineData(DashboardHost.PublicUrl, "cross-site")]
    [InlineData(DashboardHost.PublicUrl, "same-site")]
    public async Task AnotherSite_CannotOpenTheStream_EvenWithTheVisitorsCookie(string origin, string? fetchSite)
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);

        using var response = await NegotiateAsync(octocat, origin, fetchSite);

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("code").GetString().ShouldBe("live_cross_site");
    }

    [Theory]
    [InlineData(DashboardHost.PublicUrl, "same-origin")]
    [InlineData(DashboardHost.PublicUrl, null)]
    [InlineData(null, null)]
    public async Task TheDashboard_OpensTheStream(string? origin, string? fetchSite)
    {
        var octocat = await _host.SignInAsync(1, "octocat", Ct);

        using var response = await NegotiateAsync(octocat, origin, fetchSite);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    private static async Task<HttpResponseMessage> NegotiateAsync(DashboardUser user, string? origin, string? fetchSite) =>
        await user.Browser.SendAsync(
            HttpMethod.Post,
            "/hubs/live/negotiate?negotiateVersion=1",
            request =>
            {
                if (origin is not null)
                {
                    request.Headers.Add("Origin", origin);
                }

                if (fetchSite is not null)
                {
                    request.Headers.Add("Sec-Fetch-Site", fetchSite);
                }
            },
            Ct);

    /// <summary>Opens a WebSocket connection with the user's session, from the dashboard's origin.</summary>
    private async Task<Live> ConnectAsync(DashboardUser user)
    {
        var server = _host.App.Server;
        var cookie = $"{Session}={user.Browser.Cookies[Session]}";
        var connection = new HubConnectionBuilder()
            .WithUrl(new Uri(server.BaseAddress, "hubs/live"), options =>
            {
                options.Transports = HttpTransportType.WebSockets;
                options.HttpMessageHandlerFactory = _ => server.CreateHandler();
                options.Headers["Cookie"] = cookie;
                options.Headers["Origin"] = DashboardHost.PublicUrl;
                options.WebSocketFactory = async (context, cancellationToken) =>
                {
                    var client = server.CreateWebSocketClient();
                    client.ConfigureRequest = request =>
                    {
                        request.Headers.Cookie = cookie;
                        request.Headers.Origin = DashboardHost.PublicUrl;
                    };
                    return await client.ConnectAsync(context.Uri, cancellationToken);
                };
            })
            .Build();
        var updates = Channel.CreateUnbounded<LiveUpdate>();
        connection.On<LiveUpdate>("traces", update => updates.Writer.TryWrite(update));
        var closed = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.Closed += error =>
        {
            closed.TrySetResult(error);
            return Task.CompletedTask;
        };
        _connections.Add(connection);
        await connection.StartAsync(Ct);
        return new Live(connection, updates, closed.Task);
    }

    private static async Task<Guid> CreateProjectAsync(DashboardUser user, Guid organizationId, string name)
    {
        var project = await user.SendJsonAsync(
            HttpMethod.Post, $"/v1/organizations/{organizationId}/projects", new { name }, HttpStatusCode.Created, Ct);
        return project.GetProperty("id").GetGuid();
    }

    /// <summary>Publishes as the worker does, once the forwarder listens.</summary>
    private async Task PublishAsync(params TraceIncrement[] traces)
    {
        var redis = _host.App.Services.GetRequiredService<IConnectionMultiplexer>();
        var channel = _host.App.Services.GetRequiredService<RedisKeys>().LiveChannel;
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (await SubscribersAsync(redis, channel) == 0)
        {
            DateTime.UtcNow.ShouldBeLessThan(deadline, "the forwarder never subscribed");
            await Task.Delay(50, Ct);
        }

        await _host.App.Services.GetRequiredService<LivePublisher>().PublishAsync(traces);
    }

    private static async Task<long> SubscribersAsync(IConnectionMultiplexer redis, RedisChannel channel)
    {
        var reply = (RedisResult[])(await redis.GetDatabase().ExecuteAsync("PUBSUB", "NUMSUB", channel.ToString()))!;
        return (long)reply[1];
    }

    /// <summary>Moves the clock a flush at a time until the next update arrives.</summary>
    private async Task<LiveUpdate> NextAsync(Channel<LiveUpdate> updates)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            if (updates.Reader.TryRead(out var update))
            {
                return update;
            }

            DateTime.UtcNow.ShouldBeLessThan(deadline, "no live update arrived");
            _host.Time.Advance(LiveForwarder.FlushInterval);
            await Task.Delay(25, Ct);
        }
    }

    /// <summary>Two more flushes pass without anything arriving.</summary>
    private async Task ShouldStayQuietAsync(Channel<LiveUpdate> updates)
    {
        for (var i = 0; i < 2; i++)
        {
            _host.Time.Advance(LiveForwarder.FlushInterval);
            await Task.Delay(100, Ct);
        }

        updates.Reader.TryRead(out var unexpected).ShouldBeFalse($"unexpected update for {unexpected?.ProjectId}");
    }

    private TraceIncrement Increment(Guid projectId, Guid traceId, int spans, int errors)
    {
        var now = _host.Time.GetUtcNow();
        return new TraceIncrement(
            new TraceKey(projectId, traceId, DateOnly.FromDateTime(now.UtcDateTime), 14),
            now.AddSeconds(-2),
            now,
            errors > 0 ? SpanStatus.Error : SpanStatus.Ok,
            spans,
            errors,
            0,
            0,
            0m);
    }

    private sealed record Live(HubConnection Connection, Channel<LiveUpdate> Updates, Task<Exception?> Closed);
}
