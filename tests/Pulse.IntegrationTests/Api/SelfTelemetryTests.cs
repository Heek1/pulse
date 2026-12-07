extern alias api;

using System.Diagnostics.Metrics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry.Exporter;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using Pulse.Core.Ingest;
using Pulse.Data;
using Pulse.Data.ApiKeys;
using Pulse.Data.Audit;
using Pulse.Data.Entities;
using Pulse.Data.Redis;
using Pulse.IntegrationTests.Infrastructure;
using StackExchange.Redis;

namespace Pulse.IntegrationTests.Api;

/// <summary>
/// Runs on its own: the OpenTelemetry SDK listens to every ASP.NET Core host in the
/// process, so it would also record requests to other tests' hosts running alongside.
/// </summary>
[CollectionDefinition(DisableParallelization = true)]
public sealed class RunsAlone;

/// <summary>Pulse observing itself over OTLP (docs/decisions/0034).</summary>
[Collection(typeof(RunsAlone))]
public sealed class SelfTelemetryTests(InfrastructureFixture infrastructure) : IAsyncLifetime
{
    private readonly string _redisPrefix = $"test-{Guid.NewGuid():N}:";
    private TestDatabase _database = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _database = await TestDatabase.CreateAsync(infrastructure);

    public async ValueTask DisposeAsync() => await _database.DisposeAsync();

    [Fact]
    public async Task WithoutAnEndpoint_PulseExportsNothing()
    {
        await using var app = new PulseAppFactory<api::Program>(Settings());
        using var client = app.CreateClient();

        app.Services.GetService<TracerProvider>().ShouldBeNull();
        app.Services.GetService<MeterProvider>().ShouldBeNull();
    }

    [Fact]
    public async Task ThePulseApi_SendsItsOwnSpansToAProject_WithoutTracingItsOwnExportsOrHealthProbes()
    {
        var (project, key) = await CreateProjectWithKeyAsync();
        PulseAppFactory<api::Program>? app = null;
        app = new PulseAppFactory<api::Program>(
            Settings(
                ("OTEL_EXPORTER_OTLP_ENDPOINT", "http://localhost"),
                ("OTEL_EXPORTER_OTLP_PROTOCOL", "http/protobuf"),
                ("OTEL_EXPORTER_OTLP_HEADERS", $"Authorization=Bearer {key}"),
                ("OTEL_METRICS_EXPORTER", "none")),
            services => services.Configure<OtlpExporterOptions>(options =>
                options.HttpClientFactory = () => new HttpClient(new InMemoryServer(() => app!.Server.CreateHandler()))));
        await using (app)
        {
            using var client = app.CreateClient();
            (await PostSpansAsync(client, key)).ShouldBe(HttpStatusCode.Accepted);
            (await client.GetAsync(new Uri("/readyz", UriKind.Relative), Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);

            var tracer = app.Services.GetRequiredService<TracerProvider>();
            app.Services.GetService<MeterProvider>().ShouldBeNull();

            // The first flush sends the ingest request's span; a span about that export, if one
            // were recorded, would go out with the second.
            tracer.ForceFlush(10_000).ShouldBeTrue();
            tracer.ForceFlush(10_000).ShouldBeTrue();

            var spans = await QueuedSpansAsync(app, project);
            spans.ShouldContain(span => span.Name == "user.request");

            var ingest = spans.Where(span => span.Name == "POST /v1/spans").ShouldHaveSingleItem();
            ingest.ParentSpanId.ShouldBeNull();
            ingest.Trace!.Metadata!.Value.GetProperty("service.name").GetString().ShouldBe("pulse-api");
            ingest.Trace.Metadata.Value.GetProperty("service.version").GetString().ShouldNotBeNullOrEmpty();

            spans.ShouldNotContain(span => span.Name.Contains("/v1/traces", StringComparison.Ordinal));
            spans.ShouldNotContain(span => span.Name.Contains("/readyz", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task Ingest_CountsAcceptedSpans_OnThePulseMeter()
    {
        var (_, key) = await CreateProjectWithKeyAsync();
        await using var app = new PulseAppFactory<api::Program>(Settings());
        using var client = app.CreateClient();
        var meters = app.Services.GetRequiredService<IMeterFactory>();
        var counted = new List<(long Spans, object? Protocol)>();
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, meterListener) =>
            {
                if (instrument.Meter.Scope == meters && instrument.Name == "pulse.ingest.spans")
                {
                    meterListener.EnableMeasurementEvents(instrument);
                }
            },
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            lock (counted)
            {
                counted.Add((value, tags.ToArray().Single(tag => tag.Key == "pulse.ingest.protocol").Value));
            }
        });
        listener.Start();

        (await PostSpansAsync(client, key)).ShouldBe(HttpStatusCode.Accepted);
        using var otlp = new HttpRequestMessage(HttpMethod.Post, new Uri("/v1/traces", UriKind.Relative))
        {
            Content = new StringContent(OtlpJson(), Encoding.UTF8, "application/json"),
        };
        otlp.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        (await client.SendAsync(otlp, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);

        lock (counted)
        {
            counted.ShouldBe([(2L, "pulse"), (1L, "otlp")]);
        }
    }

    private Dictionary<string, string?> Settings(params (string Key, string? Value)[] extra)
    {
        var settings = new Dictionary<string, string?>
        {
            ["ConnectionStrings:Postgres"] = _database.ConnectionString,
            ["ConnectionStrings:Redis"] = infrastructure.RedisConnectionString,
            ["Pulse:Redis:KeyPrefix"] = _redisPrefix,
        };
        foreach (var (key, value) in extra)
        {
            settings[key] = value;
        }

        return settings;
    }

    private static async Task<HttpStatusCode> PostSpansAsync(HttpClient client, string key)
    {
        var now = DateTimeOffset.UtcNow;
        var spans = Enumerable.Range(1, 2).Select(i => new Dictionary<string, object?>
        {
            ["traceId"] = "4bf92f3577b34da6a3ce929d0e0e4736",
            ["spanId"] = i.ToString("x16", CultureInfo.InvariantCulture),
            ["kind"] = "chain",
            ["name"] = "user.request",
            ["startedAt"] = now.AddSeconds(-2),
            ["endedAt"] = now.AddSeconds(-1),
            ["status"] = "ok",
        });
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/v1/spans", UriKind.Relative))
        {
            Content = new StringContent(JsonSerializer.Serialize(new { spans }), Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        using var response = await client.SendAsync(request, Ct);
        return response.StatusCode;
    }

    private static string OtlpJson()
    {
        var start = DateTimeOffset.UtcNow.AddSeconds(-2).ToUnixTimeMilliseconds() * 1_000_000;
        return $$$"""
            {"resourceSpans":[{"resource":{"attributes":[{"key":"service.name","value":{"stringValue":"support-bot"}}]},
              "scopeSpans":[{"scope":{"name":"app"},"spans":[
                {"traceId":"5bf92f3577b34da6a3ce929d0e0e4736","spanId":"00f067aa0ba902b7","name":"answer","kind":1,
                 "startTimeUnixNano":"{{{start}}}","endTimeUnixNano":"{{{start + 800_000_000}}}","status":{}}]}]}]}
            """;
    }

    private static async Task<List<IngestSpan>> QueuedSpansAsync(PulseAppFactory<api::Program> app, Guid project)
    {
        var keys = app.Services.GetRequiredService<RedisKeys>();
        var redis = app.Services.GetRequiredService<IConnectionMultiplexer>().GetDatabase();
        var spans = new List<IngestSpan>();
        foreach (var entry in await redis.StreamRangeAsync(keys.SpanStream))
        {
            var body = entry.Values.Single(v => v.Name == "body").Value;
            var envelope = JsonSerializer.Deserialize<IngestEnvelope>((byte[])body!, IngestJson.Envelope)!;
            envelope.ProjectId.ShouldBe(project);
            spans.AddRange(envelope.Spans);
        }

        return spans;
    }

    private async Task<(Guid Project, string Key)> CreateProjectWithKeyAsync()
    {
        await using var setup = new PulseAppFactory<api::Program>(Settings());
        await using var scope = setup.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<DatabaseMigrator>().MigrateAsync(Ct);
        var db = scope.ServiceProvider.GetRequiredService<PulseDbContext>();
        var organization = new Organization { Id = Guid.CreateVersion7(), Name = "Pulse" };
        var project = new Project
        {
            Id = Guid.CreateVersion7(),
            OrganizationId = organization.Id,
            Name = "Pulse itself",
            Slug = $"self-{Guid.NewGuid():N}"[..16],
            RetentionDays = 7,
        };
        db.AddRange(organization, project);
        await db.SaveChangesAsync(Ct);
        var issued = await scope.ServiceProvider.GetRequiredService<ApiKeyIssuer>().IssueAsync(project.Id, "self", AuditActor.CommandLine, Ct);
        return (project.Id, issued.Key);
    }

    /// <summary>
    /// The in-memory test server, created on first use because the exporter is built while
    /// the server starts. The exporter sends with <c>HttpClient.Send</c>, which the test
    /// server does not implement.
    /// </summary>
    private sealed class InMemoryServer(Func<HttpMessageHandler> create) : HttpMessageHandler
    {
        private HttpMessageInvoker? _inner;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Inner.SendAsync(request, cancellationToken);

        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Inner.SendAsync(request, cancellationToken).GetAwaiter().GetResult();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner?.Dispose();
            }

            base.Dispose(disposing);
        }

        private HttpMessageInvoker Inner =>
            LazyInitializer.EnsureInitialized(ref _inner, () => new HttpMessageInvoker(create()));
    }
}
