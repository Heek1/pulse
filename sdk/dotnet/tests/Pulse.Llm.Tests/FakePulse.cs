using System.IO.Compression;
using System.Net;
using System.Text.Json.Nodes;

namespace Pulse.Llm.Tests;

/// <summary>A Pulse server in memory: records each request and answers as told.</summary>
internal sealed class FakePulse : HttpMessageHandler
{
    private readonly Lock _sync = new();
    private readonly List<Received> _requests = [];
    private readonly List<Received> _guardRequests = [];

    /// <summary>The answer to the n-th request for spans (from 0); 202 by default.</summary>
    public Func<int, HttpResponseMessage> Respond { get; set; } = _ => new HttpResponseMessage(HttpStatusCode.Accepted);

    /// <summary>The answer to the n-th request for Budget Guard's state (from 0); no budget by default.</summary>
    public Func<int, HttpResponseMessage> Guard { get; set; } = _ => GuardAnswer("""{"active":false}""");

    /// <summary>The requests for spans.</summary>
    public IReadOnlyList<Received> Requests
    {
        get
        {
            lock (_sync)
            {
                return [.. _requests];
            }
        }
    }

    /// <summary>The requests for Budget Guard's state.</summary>
    public IReadOnlyList<Received> GuardRequests
    {
        get
        {
            lock (_sync)
            {
                return [.. _guardRequests];
            }
        }
    }

    /// <summary>Every span Pulse received, in order.</summary>
    public IReadOnlyList<JsonObject> Spans => [.. Requests.SelectMany(request => request.Spans)];

    /// <summary>A guard state answer with <paramref name="json"/> as its body.</summary>
    public static HttpResponseMessage GuardAnswer(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken);
        var gzip = request.Content?.Headers.ContentEncoding.Contains("gzip") == true;
        var json = gzip ? Gunzip(body) : body;
        var received = new Received(request.Method, request.RequestUri!, request.Headers.ToString(), request.Content?.Headers.ToString() ?? "", json);
        var guard = request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.EndsWith("/v1/guard", StringComparison.Ordinal);
        int index;
        lock (_sync)
        {
            var list = guard ? _guardRequests : _requests;
            index = list.Count;
            list.Add(received);
        }

        return guard ? Guard(index) : Respond(index);
    }

    private static byte[] Gunzip(byte[] body)
    {
        using var input = new MemoryStream(body);
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        gzip.CopyTo(output);
        return output.ToArray();
    }

    internal sealed record Received(HttpMethod Method, Uri Uri, string Headers, string ContentHeaders, byte[] Json)
    {
        public IEnumerable<JsonObject> Spans => JsonNode.Parse(Json)!["spans"]!.AsArray().Select(span => span!.AsObject());
    }
}

/// <summary>Builds clients that send to a <see cref="FakePulse"/>.</summary>
internal static class TestClients
{
    public static PulseClient Create(FakePulse pulse, Action<PulseOptions>? configure = null, TimeProvider? time = null)
    {
        var options = new PulseOptions { ApiKey = "pk_test_key", HttpHandler = pulse, Endpoint = "http://pulse.test" };
        configure?.Invoke(options);
        return new PulseClient(Config.Resolve(options, _ => null), time);
    }
}
