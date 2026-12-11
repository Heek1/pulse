extern alias api;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Pulse.Core.Ingest;
using Pulse.Core.Otlp;
using Pulse.Data;
using Pulse.Data.ApiKeys;
using Pulse.Data.Audit;
using Pulse.Data.Entities;
using Pulse.Data.Redis;
using Pulse.IntegrationTests.Infrastructure;
using StackExchange.Redis;
using SpanKind = Pulse.Core.Ingest.SpanKind;

namespace Pulse.IntegrationTests.Api;

/// <summary>
/// OTLP over gRPC (docs/decisions/0043), against a real Kestrel server: gRPC needs
/// HTTP/2 over a socket, which the in-memory test server does not offer.
/// </summary>
public sealed class OtlpGrpcIngestTests(InfrastructureFixture infrastructure) : IAsyncLifetime
{
    private const string TraceId = "4bf92f3577b34da6a3ce929d0e0e4736";
    private const string SpanId = "00f067aa0ba902b7";
    private const string WrongKey = "pk_bbbbbbbbbb_bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    private TestDatabase _database = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _database = await TestDatabase.CreateAsync(infrastructure);

    public async ValueTask DisposeAsync() => await _database.DisposeAsync();

    [Fact]
    public async Task TheOpenTelemetrySdk_ExportsGenAiSpans_OverGrpc()
    {
        await using var server = await StartAsync();
        using var source = new ActivitySource("pulse-otlp-grpc-test");
        using (var provider = Sdk.CreateTracerProviderBuilder()
            .AddSource(source.Name)
            .ConfigureResource(resource => resource.AddService("support-bot"))
            .AddOtlpExporter(options =>
            {
                options.Endpoint = server.GrpcAddress;
                options.Protocol = OtlpExportProtocol.Grpc;
                options.Headers = $"Authorization=Bearer {server.Key}";
                options.ExportProcessorType = ExportProcessorType.Simple;
            })
            .Build())
        {
            Activity.Current = null;
            using (var chat = source.StartActivity("chat claude-opus-5-5", ActivityKind.Client)!)
            {
                chat.SetTag("gen_ai.operation.name", "chat");
                chat.SetTag("gen_ai.provider.name", "anthropic");
                chat.SetTag("gen_ai.request.model", "claude-opus-5-5");
                chat.SetTag("gen_ai.usage.input_tokens", 1200);
                chat.SetTag("gen_ai.usage.output_tokens", 340);
            }

            provider.ForceFlush(10_000).ShouldBeTrue();
        }

        var span = (await server.QueuedSpansAsync()).ShouldHaveSingleItem();
        span.Kind.ShouldBe(SpanKind.Llm);
        span.Provider.ShouldBe("anthropic");
        span.Model.ShouldBe("claude-opus-5-5");
        span.InputTokens.ShouldBe(1200);
        span.OutputTokens.ShouldBe(340);
    }

    [Fact]
    public async Task AGzipMessage_IsAccepted_WithStatusOkInTrailers()
    {
        await using var server = await StartAsync();

        using var response = await server.SendAsync(server.Request(Frame(Gzip(ExportRequest(DateTimeOffset.UtcNow)), compressed: true), "gzip"));

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Version.ShouldBe(HttpVersion.Version20);
        response.Content.Headers.ContentType!.MediaType.ShouldBe(GrpcWire.ContentType);
        (await response.Content.ReadAsByteArrayAsync(Ct)).ShouldBe(new byte[5]); // an empty ExportTraceServiceResponse
        response.TrailingHeaders.GetValues(GrpcWire.StatusHeader).ShouldBe(["0"]);
        (await server.QueuedSpansAsync()).ShouldHaveSingleItem().SpanId.ShouldBe(Convert.ToInt64(SpanId, 16));
    }

    [Fact]
    public async Task ASpanOutsideRetention_IsAPartialSuccess()
    {
        await using var server = await StartAsync();

        using var response = await server.SendAsync(server.Request(Frame(ExportRequest(DateTimeOffset.UtcNow.AddDays(-8)))));

        response.TrailingHeaders.GetValues(GrpcWire.StatusHeader).ShouldBe(["0"]);
        var body = await response.Content.ReadAsByteArrayAsync(Ct);
        GrpcWire.ReadPrefix(body).ShouldBe((false, (uint)(body.Length - GrpcWire.PrefixLength)));
        body[5..9].ShouldBe(new byte[] { 0x0A, (byte)(body.Length - 7), 0x08, 0x01 }); // partial_success { rejected_spans: 1 }
        Encoding.UTF8.GetString(body).ShouldContain($"span {SpanId}.startedAt must be within the last 7 days.");
        (await server.QueuedSpansAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task AWrongOrMissingKey_IsUnauthenticated()
    {
        await using var server = await StartAsync();

        using var wrong = server.Request(Frame(ExportRequest(DateTimeOffset.UtcNow)));
        wrong.Headers.Authorization = new AuthenticationHeaderValue("Bearer", WrongKey);
        (await ShouldFailAsync(await server.SendAsync(wrong), GrpcWire.Unauthenticated)).ShouldContain("authorization: Bearer");

        using var missing = server.Request(Frame(ExportRequest(DateTimeOffset.UtcNow)));
        missing.Headers.Authorization = null;
        await ShouldFailAsync(await server.SendAsync(missing), GrpcWire.Unauthenticated);
        (await server.QueuedSpansAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task RepeatedWrongKeys_AreThrottled_WithRetryInfo()
    {
        await using var server = await StartAsync(("Pulse:Ingest:AuthFailuresPerMinute", "1"));

        using var first = server.Request(Frame(ExportRequest(DateTimeOffset.UtcNow)));
        first.Headers.Authorization = new AuthenticationHeaderValue("Bearer", WrongKey);
        await ShouldFailAsync(await server.SendAsync(first), GrpcWire.Unauthenticated);

        using var second = server.Request(Frame(ExportRequest(DateTimeOffset.UtcNow)));
        second.Headers.Authorization = new AuthenticationHeaderValue("Bearer", WrongKey);
        using var throttled = await server.SendAsync(second);
        await ShouldFailAsync(throttled, GrpcWire.ResourceExhausted);
        Encoding.ASCII.GetString(RetryDetails(throttled)).ShouldContain("type.googleapis.com/google.rpc.RetryInfo");
    }

    [Fact]
    public async Task AnUndecodableMessage_IsAnInvalidArgument()
    {
        await using var server = await StartAsync();

        using var response = await server.SendAsync(server.Request(Frame([0x0A, 0x05, 0x01])));

        (await ShouldFailAsync(response, GrpcWire.InvalidArgument)).ShouldBe("The protobuf message ends early.");
        response.Headers.Contains(GrpcWire.DetailsHeader).ShouldBeFalse();
    }

    [Fact]
    public async Task TwoMessages_AreAnInvalidArgument()
    {
        await using var server = await StartAsync();
        var message = Frame(ExportRequest(DateTimeOffset.UtcNow));

        using var response = await server.SendAsync(server.Request([.. message, .. message]));

        (await ShouldFailAsync(response, GrpcWire.InvalidArgument)).ShouldBe("Send one message per call.");
        (await server.QueuedSpansAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task ACompressedMessage_WithoutAnEncoding_IsAnInvalidArgument()
    {
        await using var server = await StartAsync();

        using var response = await server.SendAsync(server.Request(Frame(Gzip(ExportRequest(DateTimeOffset.UtcNow)), compressed: true)));

        (await ShouldFailAsync(response, GrpcWire.InvalidArgument)).ShouldContain("grpc-encoding");
    }

    [Fact]
    public async Task AnUnknownEncoding_IsUnimplemented_AndNamesTheSupportedOnes()
    {
        await using var server = await StartAsync();

        using var response = await server.SendAsync(server.Request(Frame(ExportRequest(DateTimeOffset.UtcNow)), "snappy"));

        await ShouldFailAsync(response, GrpcWire.Unimplemented);
        response.Headers.GetValues(GrpcWire.AcceptEncodingHeader).ShouldBe(["gzip,identity"]);
    }

    [Fact]
    public async Task AMessageOverTheLimit_IsResourceExhausted_WithoutRetryInfo()
    {
        await using var server = await StartAsync();
        var prefix = new byte[GrpcWire.PrefixLength];
        BinaryPrimitives.WriteUInt32BigEndian(prefix.AsSpan(1), OtlpLimits.MaxBodyBytes + 1);

        using var response = await server.SendAsync(server.Request([.. prefix, 0x0A]));

        (await ShouldFailAsync(response, GrpcWire.ResourceExhausted)).ShouldContain("4 MiB");
        response.Headers.Contains(GrpcWire.DetailsHeader).ShouldBeFalse();
    }

    [Fact]
    public async Task OverTheKeysRateLimit_IsResourceExhausted_WithRetryInfo()
    {
        await using var server = await StartAsync(("Pulse:Ingest:KeyBurst", "1"), ("Pulse:Ingest:KeyRequestsPerSecond", "0.01"));

        using var first = await server.SendAsync(server.Request(Frame(ExportRequest(DateTimeOffset.UtcNow))));
        first.TrailingHeaders.GetValues(GrpcWire.StatusHeader).ShouldBe(["0"]);
        using var limited = await server.SendAsync(server.Request(Frame(ExportRequest(DateTimeOffset.UtcNow))));

        await ShouldFailAsync(limited, GrpcWire.ResourceExhausted);
        Encoding.ASCII.GetString(RetryDetails(limited)).ShouldContain("type.googleapis.com/google.rpc.RetryInfo");
    }

    [Fact]
    public async Task AFullQueue_IsUnavailable_WithTheBackpressureDelay()
    {
        await using var server = await StartAsync(("Pulse:Ingest:MaxBacklog", "1"), ("Pulse:Ingest:BackpressureRetryAfterSeconds", "7"));

        using var first = await server.SendAsync(server.Request(Frame(ExportRequest(DateTimeOffset.UtcNow))));
        first.TrailingHeaders.GetValues(GrpcWire.StatusHeader).ShouldBe(["0"]);
        using var refused = await server.SendAsync(server.Request(Frame(ExportRequest(DateTimeOffset.UtcNow))));

        await ShouldFailAsync(refused, GrpcWire.Unavailable);
        RetryDetails(refused)[^4..].ShouldBe(new byte[] { 0x0A, 0x02, 0x08, 0x07 }); // RetryInfo { retry_delay: { seconds: 7 } }
        (await server.QueuedSpansAsync()).Count.ShouldBe(1);
    }

    [Fact]
    public async Task AnotherContentType_IsAnHttp415()
    {
        await using var server = await StartAsync();
        using var request = server.Request(Frame(ExportRequest(DateTimeOffset.UtcNow)));
        request.Content!.Headers.ContentType = new MediaTypeHeaderValue("application/x-protobuf");

        using var response = await server.SendAsync(request);

        response.StatusCode.ShouldBe(HttpStatusCode.UnsupportedMediaType);
    }

    [Fact]
    public async Task Http11_IsRefused_BecauseItCannotCarryTrailers()
    {
        await using var server = await StartAsync();
        using var request = server.Request(Frame(ExportRequest(DateTimeOffset.UtcNow)));
        request.RequestUri = new Uri(server.Http11Address, GrpcWire.ExportPath);
        request.Version = HttpVersion.Version11;

        using var response = await server.SendAsync(request);

        response.StatusCode.ShouldBe(HttpStatusCode.UpgradeRequired);
        (await server.QueuedSpansAsync()).ShouldBeEmpty();
    }

    private async Task<GrpcServer> StartAsync(params (string Key, string Value)[] settings)
    {
        var values = new Dictionary<string, string?>
        {
            ["ConnectionStrings:Postgres"] = _database.ConnectionString,
            ["ConnectionStrings:Redis"] = infrastructure.RedisConnectionString,
            ["Pulse:Redis:KeyPrefix"] = $"test-{Guid.NewGuid():N}:",
        };
        foreach (var (key, value) in settings)
        {
            values[key] = value;
        }

        var app = new PulseAppFactory<api::Program>(values);
        ListenOptions grpc = null!;
        ListenOptions http11 = null!;
        app.UseKestrel(kestrel =>
        {
            kestrel.Listen(IPAddress.Loopback, 0, listen =>
            {
                listen.Protocols = HttpProtocols.Http2;
                grpc = listen;
            });
            kestrel.Listen(IPAddress.Loopback, 0, listen =>
            {
                listen.Protocols = HttpProtocols.Http1;
                http11 = listen;
            });
        });
        app.StartServer();

        var (project, apiKey) = await CreateProjectWithKeyAsync(app);
        return new GrpcServer(app, grpc.IPEndPoint!.Port, http11.IPEndPoint!.Port, project, apiKey);
    }

    /// <summary>A failed call is trailers-only: the status in the headers, no message.</summary>
    /// <returns>The decoded <c>grpc-message</c>.</returns>
    private static async Task<string> ShouldFailAsync(HttpResponseMessage response, int code)
    {
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.ShouldBe(GrpcWire.ContentType);
        response.Headers.GetValues(GrpcWire.StatusHeader).ShouldBe([code.ToString(CultureInfo.InvariantCulture)]);
        (await response.Content.ReadAsByteArrayAsync(Ct)).ShouldBeEmpty();
        return Uri.UnescapeDataString(response.Headers.GetValues(GrpcWire.MessageHeader).Single());
    }

    private static byte[] RetryDetails(HttpResponseMessage response)
    {
        var encoded = response.Headers.GetValues(GrpcWire.DetailsHeader).Single();
        return Convert.FromBase64String(encoded.PadRight((encoded.Length + 3) / 4 * 4, '='));
    }

    /// <summary>An <c>ExportTraceServiceRequest</c> with one span, written field by field.</summary>
    private static byte[] ExportRequest(DateTimeOffset start)
    {
        var startNano = (ulong)start.ToUnixTimeMilliseconds() * 1_000_000;
        byte[] span =
        [
            .. Len(1, Convert.FromHexString(TraceId)),
            .. Len(2, Convert.FromHexString(SpanId)),
            .. Len(5, "answer_ticket"u8.ToArray()),
            .. Fixed64(7, startNano),
            .. Fixed64(8, startNano + 800_000_000),
        ];

        // resource_spans { scope_spans { spans { ... } } }
        return Len(1, Len(2, Len(2, span)));
    }

    private static byte[] Len(int field, byte[] value) => [.. Varint((ulong)((field << 3) | 2)), .. Varint((ulong)value.Length), .. value];

    private static byte[] Fixed64(int field, ulong value)
    {
        var bytes = new byte[9];
        bytes[0] = (byte)((field << 3) | 1);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(1), value);
        return bytes;
    }

    private static byte[] Varint(ulong value)
    {
        var bytes = new List<byte>();
        while (value >= 0x80)
        {
            bytes.Add((byte)(value | 0x80));
            value >>= 7;
        }

        bytes.Add((byte)value);
        return [.. bytes];
    }

    private static byte[] Frame(byte[] message, bool compressed = false)
    {
        var frame = GrpcWire.Frame(message);
        frame[0] = compressed ? (byte)1 : (byte)0;
        return frame;
    }

    private static byte[] Gzip(byte[] payload)
    {
        using var buffer = new MemoryStream();
        using (var gzip = new GZipStream(buffer, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            gzip.Write(payload);
        }

        return buffer.ToArray();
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
        return (project.Id, (await scope.ServiceProvider.GetRequiredService<ApiKeyIssuer>().IssueAsync(project.Id, "otlp-grpc", AuditActor.CommandLine, Ct)).Key);
    }

    /// <summary>The API on two loopback ports: HTTP/2 for gRPC, HTTP/1.1 to show it is refused there.</summary>
    private sealed class GrpcServer(PulseAppFactory<api::Program> app, int grpcPort, int http11Port, Guid project, string key) : IAsyncDisposable
    {
        private readonly HttpClient _client = new();

        public Uri GrpcAddress { get; } = new($"http://127.0.0.1:{grpcPort}");

        public Uri Http11Address { get; } = new($"http://127.0.0.1:{http11Port}");

        public string Key => key;

        /// <summary>A call as a gRPC client makes it: HTTP/2 without TLS, the project key as metadata.</summary>
        public HttpRequestMessage Request(byte[] body, string? encoding = null)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, new Uri(GrpcAddress, GrpcWire.ExportPath))
            {
                Content = new ByteArrayContent(body),
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            request.Content.Headers.ContentType = new MediaTypeHeaderValue(GrpcWire.ContentType);
            request.Headers.TryAddWithoutValidation("te", "trailers");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            if (encoding is not null)
            {
                request.Headers.TryAddWithoutValidation(GrpcWire.EncodingHeader, encoding);
            }

            return request;
        }

        public Task<HttpResponseMessage> SendAsync(HttpRequestMessage request) => _client.SendAsync(request, Ct);

        public async Task<List<IngestSpan>> QueuedSpansAsync()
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

        public async ValueTask DisposeAsync()
        {
            _client.Dispose();
            await app.DisposeAsync();
        }
    }
}
