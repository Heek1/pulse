extern alias api;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Pulse.Core.Ingest;
using Pulse.Data;
using Pulse.Data.ApiKeys;
using Pulse.Data.Audit;
using Pulse.Data.Entities;
using Pulse.Data.Redis;
using Pulse.IntegrationTests.Infrastructure;
using StackExchange.Redis;
using SpanKind = Pulse.Core.Ingest.SpanKind;

namespace Pulse.IntegrationTests.Api;

/// <summary><c>POST /v1/traces</c>: OTLP/HTTP from OpenTelemetry instrumentation (docs/decisions/0030).</summary>
public sealed class OtlpIngestTests(InfrastructureFixture infrastructure) : IAsyncLifetime
{
    private const string TraceId = "4bf92f3577b34da6a3ce929d0e0e4736";
    private static readonly string[] Tags = ["beta"];

    private TestDatabase _database = null!;
    private PulseAppFactory<api::Program> _app = null!;
    private string _key = null!;
    private Guid _project;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _database = await TestDatabase.CreateAsync(infrastructure);
        _app = new PulseAppFactory<api::Program>(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Postgres"] = _database.ConnectionString,
            ["ConnectionStrings:Redis"] = infrastructure.RedisConnectionString,
            ["Pulse:Redis:KeyPrefix"] = $"test-{Guid.NewGuid():N}:",
        });
        (_project, _key) = await CreateProjectWithKeyAsync(_app);
    }

    public async ValueTask DisposeAsync()
    {
        await _app.DisposeAsync();
        await _database.DisposeAsync();
    }

    [Fact]
    public async Task TheOpenTelemetrySdk_ExportsGenAiSpans_OverProtobuf()
    {
        using var source = new ActivitySource("pulse-otlp-test");
        using (var provider = Sdk.CreateTracerProviderBuilder()
            .AddSource(source.Name)
            .ConfigureResource(resource => resource.AddService("support-bot", serviceVersion: "1.4.0"))
            .AddOtlpExporter(options =>
            {
                options.Endpoint = new Uri("http://localhost/v1/traces");
                options.Protocol = OtlpExportProtocol.HttpProtobuf;
                options.Headers = $"Authorization=Bearer {_key}";
                options.ExportProcessorType = ExportProcessorType.Simple;
                options.HttpClientFactory = () => new HttpClient(new SynchronousHandler(_app.Server.CreateHandler()));
            })
            .Build())
        {
            Activity.Current = null;
            using (var answer = source.StartActivity("answer_ticket")!)
            {
                answer.SetTag("user.id", "user-7");
                answer.SetTag("pulse.tags", Tags);
                using var chat = source.StartActivity("chat claude-opus-5-5", ActivityKind.Client)!;
                chat.SetTag("gen_ai.operation.name", "chat");
                chat.SetTag("gen_ai.provider.name", "anthropic");
                chat.SetTag("gen_ai.request.model", "claude-opus-5-5");
                chat.SetTag("gen_ai.usage.input_tokens", 1200);
                chat.SetTag("gen_ai.usage.output_tokens", 340);
                chat.SetTag("gen_ai.input.messages", """[{"role":"user","parts":[{"type":"text","content":"Where is my order?"}]}]""");
                chat.SetStatus(ActivityStatusCode.Error, "overloaded");
            }

            provider.ForceFlush(10_000).ShouldBeTrue();
        }

        var spans = await QueuedSpansAsync();
        spans.Count.ShouldBe(2);
        var root = spans.Single(s => s.ParentSpanId is null);
        root.Kind.ShouldBe(SpanKind.Chain);
        root.Trace!.Name.ShouldBe("answer_ticket");
        root.Trace.UserRef.ShouldBe("user-7");
        root.Trace.Tags.ShouldBe(["beta"]);
        root.Trace.Metadata!.Value.GetProperty("service.name").GetString().ShouldBe("support-bot");
        root.Trace.Metadata.Value.GetProperty("service.version").GetString().ShouldBe("1.4.0");

        var chatSpan = spans.Single(s => s.ParentSpanId is not null);
        chatSpan.ParentSpanId.ShouldBe(root.SpanId);
        chatSpan.TraceId.ShouldBe(root.TraceId);
        chatSpan.Kind.ShouldBe(SpanKind.Llm);
        chatSpan.Provider.ShouldBe("anthropic");
        chatSpan.Model.ShouldBe("claude-opus-5-5");
        chatSpan.InputTokens.ShouldBe(1200);
        chatSpan.OutputTokens.ShouldBe(340);
        chatSpan.Status.ShouldBe(SpanStatus.Error);
        chatSpan.ErrorMessage.ShouldBe("overloaded");
        chatSpan.Input!.Value[0].GetProperty("role").GetString().ShouldBe("user");
        (chatSpan.EndedAt - chatSpan.StartedAt).ShouldBeLessThan(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task JsonExport_IsAccepted_AndMapped()
    {
        using var response = await PostAsync(Json(ChatSpanJson("00f067aa0ba902b7", DateTimeOffset.UtcNow)));

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.ShouldBe("application/json");
        (await response.Content.ReadAsStringAsync(Ct)).ShouldBe("{}");

        var span = (await QueuedSpansAsync()).ShouldHaveSingleItem();
        span.TraceId.ShouldBe(Guid.ParseExact(TraceId, "N"));
        span.Provider.ShouldBe("openai");
        span.Model.ShouldBe("gpt-4.1-mini");
        span.InputTokens.ShouldBe(900);
        span.Output!.Value.GetRawText().ShouldBe("""[{"role":"assistant","content":"Hello"}]""");
    }

    [Fact]
    public async Task GzipJson_IsAccepted()
    {
        using var response = await PostAsync(Gzip(Encoding.UTF8.GetBytes(ChatSpanJson("00f067aa0ba902b7", DateTimeOffset.UtcNow)), "application/json"));

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await QueuedSpansAsync()).Count.ShouldBe(1);
    }

    [Fact]
    public async Task BadSpans_AreAPartialSuccess_AndTheRestAreKept()
    {
        var now = DateTimeOffset.UtcNow;
        var body = $$$"""
            {"resourceSpans":[{"scopeSpans":[{"spans":[
              {{{SpanJson("00f067aa0ba902b7", now)}}},
              {{{SpanJson("00f067aa0ba902b8", now.AddDays(-8))}}}
            ]}]}]}
            """;

        using var response = await PostAsync(Json(body));

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var partial = (await ReadJsonAsync(response)).GetProperty("partialSuccess");
        partial.GetProperty("rejectedSpans").GetString().ShouldBe("1");
        partial.GetProperty("errorMessage").GetString().ShouldBe("span 00f067aa0ba902b8.startedAt must be within the last 7 days.");
        (await QueuedSpansAsync()).ShouldHaveSingleItem().SpanId.ShouldBe(Convert.ToInt64("00f067aa0ba902b7", 16));
    }

    [Fact]
    public async Task UnsupportedMediaType_Returns415_WithAStatus()
    {
        using var response = await PostAsync(new StringContent("hello", Encoding.UTF8, "text/plain"));

        response.StatusCode.ShouldBe(HttpStatusCode.UnsupportedMediaType);
        var status = await ReadJsonAsync(response);
        status.GetProperty("code").GetInt32().ShouldBe(3);
        status.GetProperty("message").GetString()!.ShouldContain("application/x-protobuf");
    }

    [Fact]
    public async Task MalformedProtobuf_Returns400_InProtobuf()
    {
        var content = new ByteArrayContent([0x0A, 0x05, 0x01]);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/x-protobuf");

        using var response = await PostAsync(content);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        response.Content.Headers.ContentType!.MediaType.ShouldBe("application/x-protobuf");
        var body = await response.Content.ReadAsByteArrayAsync(Ct);
        body[..2].ShouldBe(new byte[] { 0x08, 0x03 }); // google.rpc.Status { code: INVALID_ARGUMENT }
        (await QueuedSpansAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task MalformedJson_Returns400()
    {
        using var response = await PostAsync(Json("""{"resourceSpans":"""));

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await ReadJsonAsync(response)).GetProperty("message").GetString().ShouldBe("The body is not valid JSON.");
    }

    [Fact]
    public async Task MissingKey_Returns401()
    {
        using var client = _app.CreateClient();
        using var response = await client.PostAsync(new Uri("/v1/traces", UriKind.Relative), Json("{}"), Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await QueuedSpansAsync()).ShouldBeEmpty();
    }

    private static string ChatSpanJson(string spanId, DateTimeOffset start) => $$$"""
        {"resourceSpans":[{"resource":{"attributes":[{"key":"service.name","value":{"stringValue":"support-bot"}}]},
          "scopeSpans":[{"scope":{"name":"openllmetry"},"spans":[{{{SpanJson(spanId, start)}}}]}]}]}
        """;

    private static string SpanJson(string spanId, DateTimeOffset start)
    {
        var startNano = (start.ToUnixTimeMilliseconds() * 1_000_000).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var endNano = ((start.ToUnixTimeMilliseconds() + 800) * 1_000_000).ToString(System.Globalization.CultureInfo.InvariantCulture);
        return $$$"""
            {"traceId":"{{{TraceId}}}","spanId":"{{{spanId}}}","name":"openai.chat","kind":3,
             "startTimeUnixNano":"{{{startNano}}}","endTimeUnixNano":"{{{endNano}}}",
             "attributes":[
               {"key":"gen_ai.system","value":{"stringValue":"openai"}},
               {"key":"gen_ai.request.model","value":{"stringValue":"gpt-4.1-mini"}},
               {"key":"gen_ai.usage.prompt_tokens","value":{"intValue":"900"}},
               {"key":"gen_ai.usage.completion_tokens","value":{"intValue":"120"}},
               {"key":"gen_ai.completion.0.role","value":{"stringValue":"assistant"}},
               {"key":"gen_ai.completion.0.content","value":{"stringValue":"Hello"}}],
             "status":{}}
            """;
    }

    private async Task<HttpResponseMessage> PostAsync(HttpContent content)
    {
        using var client = _app.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/v1/traces", UriKind.Relative)) { Content = content };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _key);
        return await client.SendAsync(request, Ct);
    }

    private async Task<List<IngestSpan>> QueuedSpansAsync()
    {
        var keys = _app.Services.GetRequiredService<RedisKeys>();
        var redis = _app.Services.GetRequiredService<IConnectionMultiplexer>().GetDatabase();
        var entries = await redis.StreamRangeAsync(keys.SpanStream);
        var spans = new List<IngestSpan>();
        foreach (var entry in entries)
        {
            var body = entry.Values.Single(v => v.Name == "body").Value;
            var envelope = JsonSerializer.Deserialize<IngestEnvelope>((byte[])body!, IngestJson.Envelope)!;
            envelope.ProjectId.ShouldBe(_project);
            spans.AddRange(envelope.Spans);
        }

        return spans;
    }

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        return document.RootElement.Clone();
    }

    private static StringContent Json(string json) => new(json, Encoding.UTF8, "application/json");

    private static ByteArrayContent Gzip(byte[] payload, string mediaType)
    {
        using var buffer = new MemoryStream();
        using (var gzip = new GZipStream(buffer, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            gzip.Write(payload);
        }

        var content = new ByteArrayContent(buffer.ToArray());
        content.Headers.ContentType = new MediaTypeHeaderValue(mediaType);
        content.Headers.ContentEncoding.Add("gzip");
        return content;
    }

    private static async Task<(Guid Project, string Key)> CreateProjectWithKeyAsync(PulseAppFactory<api::Program> app)
    {
        await using var scope = app.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<DatabaseMigrator>().MigrateAsync(Ct);
        var db = scope.ServiceProvider.GetRequiredService<PulseDbContext>();
        var organization = new Organization { Id = Guid.CreateVersion7(), Name = "Acme" };
        var project = new Project
        {
            Id = Guid.CreateVersion7(),
            OrganizationId = organization.Id,
            Name = "Support bot",
            Slug = $"bot-{Guid.NewGuid():N}"[..16],
            RetentionDays = 7,
        };
        db.AddRange(organization, project);
        await db.SaveChangesAsync(Ct);
        return (project.Id, (await scope.ServiceProvider.GetRequiredService<ApiKeyIssuer>().IssueAsync(project.Id, "otlp", AuditActor.CommandLine, Ct)).Key);
    }

    /// <summary>
    /// The exporter sends with <c>HttpClient.Send</c>; sockets support that, the
    /// in-memory test server only answers <c>SendAsync</c>.
    /// </summary>
    private sealed class SynchronousHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken) =>
            SendAsync(request, cancellationToken).GetAwaiter().GetResult();
    }
}
