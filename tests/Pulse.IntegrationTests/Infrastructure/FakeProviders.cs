using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;

namespace Pulse.IntegrationTests.Infrastructure;

/// <summary>
/// Stands in for OpenAI's and Anthropic's APIs behind Replay's HTTP client: answers
/// each host with what a test sets and keeps every request. Nothing leaves the machine.
/// </summary>
public sealed class FakeProviders : HttpMessageHandler
{
    private readonly ConcurrentQueue<SentRequest> _requests = new();

    public HttpStatusCode OpenAiStatus { get; set; } = HttpStatusCode.OK;

    public string OpenAiBody { get; set; } = ChatCompletion("Tomorrow.", "gpt-4.1-mini-2025-04-14", 1_000, 100);

    public HttpStatusCode AnthropicStatus { get; set; } = HttpStatusCode.OK;

    public string AnthropicBody { get; set; } = FakeAnthropic.Message("Demain.");

    public IReadOnlyList<SentRequest> Requests => [.. _requests];

    /// <summary>A chat completions response with one choice.</summary>
    public static string ChatCompletion(string content, string model, int promptTokens, int completionTokens) => JsonSerializer.Serialize(new
    {
        id = "chatcmpl-fake",
        @object = "chat.completion",
        model,
        choices = new[] { new { index = 0, message = new { role = "assistant", content }, finish_reason = "stop" } },
        usage = new { prompt_tokens = promptTokens, completion_tokens = completionTokens, total_tokens = promptTokens + completionTokens },
    });

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var headers = request.Headers.Concat(request.Content?.Headers ?? Enumerable.Empty<KeyValuePair<string, IEnumerable<string>>>())
            .ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase);
        var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
        _requests.Enqueue(new SentRequest(request.Method, request.RequestUri!, headers, body));
        (HttpStatusCode Status, string Answer) reply = request.RequestUri!.Host switch
        {
            "api.openai.com" => (OpenAiStatus, OpenAiBody),
            "api.anthropic.com" => (AnthropicStatus, AnthropicBody),
            _ => (HttpStatusCode.MisdirectedRequest, "{}"),
        };
        return new HttpResponseMessage(reply.Status) { Content = new StringContent(reply.Answer, Encoding.UTF8, "application/json") };
    }
}
