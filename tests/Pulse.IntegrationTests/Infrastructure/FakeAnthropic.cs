using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;

namespace Pulse.IntegrationTests.Infrastructure;

/// <summary>
/// Answers the Messages API with whatever a test sets and keeps every request, so
/// tests can see exactly what Pulse sends to Anthropic. Nothing leaves the machine.
/// </summary>
public sealed class FakeAnthropic : HttpMessageHandler
{
    private readonly ConcurrentQueue<SentRequest> _requests = new();

    public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;

    public string Body { get; set; } = Message("{}");

    public IReadOnlyList<SentRequest> Requests => [.. _requests];

    /// <summary>A Messages API response with one text block.</summary>
    public static string Message(string text, string stopReason = "end_turn") => JsonSerializer.Serialize(new
    {
        id = "msg_fake",
        type = "message",
        role = "assistant",
        model = "claude-opus-5-5",
        content = new[] { new { type = "text", text } },
        stop_reason = stopReason,
        stop_sequence = (string?)null,
        usage = new { input_tokens = 900, output_tokens = 60 },
    });

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var headers = request.Headers.Concat(request.Content?.Headers ?? Enumerable.Empty<KeyValuePair<string, IEnumerable<string>>>())
            .ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase);
        var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
        _requests.Enqueue(new SentRequest(request.Method, request.RequestUri!, headers, body));
        return new HttpResponseMessage(Status) { Content = new StringContent(Body, Encoding.UTF8, "application/json") };
    }
}

/// <summary>A request Pulse sent to <see cref="FakeAnthropic"/>.</summary>
public sealed record SentRequest(HttpMethod Method, Uri Uri, IReadOnlyDictionary<string, string> Headers, string Body)
{
    public JsonElement Json => JsonDocument.Parse(Body).RootElement.Clone();
}
