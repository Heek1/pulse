using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Anthropic;
using Anthropic.Exceptions;
using Anthropic.Models.Messages;
using Microsoft.Extensions.Options;
using Pulse.Core.Alerts;
using Pulse.Core.IO;
using Pulse.Core.Replay;
using Pulse.Data.Outbound;

namespace Pulse.Data.Replay;

/// <summary>Why a replay or a grading did not get an answer; shown in Pulse's words, never the provider's.</summary>
public enum ReplayFailure
{
    None,

    /// <summary>The provider refused the project's key (401, 403).</summary>
    KeyRejected,

    /// <summary>The provider refused the request: usually a model it does not know, or a prompt too long for it (400, 404, 422).</summary>
    Refused,

    /// <summary>The provider's own rate limit or quota (429).</summary>
    RateLimited,

    /// <summary>The provider failed (5xx, or any other status).</summary>
    ProviderError,

    /// <summary>No answer within the time allowed.</summary>
    Timeout,

    /// <summary>No connection: DNS, the fence, TLS or the network.</summary>
    Network,

    /// <summary>The answer was larger than Replay reads, or not in the provider's shape.</summary>
    Unreadable,
}

/// <summary>One call to a provider: its answer, or why there is none.</summary>
public sealed record ReplayCall(
    ReplayFailure Failure,
    string? Output,
    long? InputTokens,
    long? OutputTokens,
    string? Model,
    string? FinishReason,
    double DurationMs)
{
    public bool Succeeded => Failure == ReplayFailure.None;

    public static string Name(ReplayFailure failure) => failure switch
    {
        ReplayFailure.None => "ok",
        ReplayFailure.KeyRejected => "key_rejected",
        ReplayFailure.Refused => "refused",
        ReplayFailure.RateLimited => "rate_limited",
        ReplayFailure.ProviderError => "provider_error",
        ReplayFailure.Timeout => "timeout",
        ReplayFailure.Network => "network",
        ReplayFailure.Unreadable => "unreadable",
        _ => throw new ArgumentOutOfRangeException(nameof(failure)),
    };

    /// <summary>The failure a provider's HTTP status means.</summary>
    public static ReplayFailure FromStatus(int status) => status switch
    {
        401 or 403 => ReplayFailure.KeyRejected,
        400 or 404 or 413 or 422 => ReplayFailure.Refused,
        429 => ReplayFailure.RateLimited,
        408 or 504 => ReplayFailure.Timeout,
        _ => ReplayFailure.ProviderError,
    };
}

/// <summary>Calls one provider with a project's key (docs/decisions/0035).</summary>
public interface IReplayClient
{
    /// <summary><c>openai</c> or <c>anthropic</c>.</summary>
    string Provider { get; }

    Task<ReplayCall> CallAsync(string apiKey, string model, ReplayPrompt prompt, int maxTokens, CancellationToken cancellationToken);
}

/// <summary>The fenced HTTP client every replay and every grading goes through.</summary>
internal static class ReplayHttp
{
    /// <summary>
    /// Pulse's own activity source, by name: the hosting layer listens to every
    /// source called <c>Pulse</c>, and this assembly does not reference it.
    /// </summary>
    private static readonly ActivitySource Source = new(
        "Pulse",
        typeof(ReplayHttp).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0");

    public const string ClientName = "pulse-replay";
    public const string UserAgent = "Pulse-Replay/1";
    public const long MaxResponseBytes = 1024 * 1024;
    public static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Public addresses only, no proxy, no redirects; decompressed here, so the size limit counts what is read.</summary>
    public static SocketsHttpHandler CreateHandler(Func<string, CancellationToken, Task<IPAddress[]>>? resolve = null)
    {
        var handler = FencedHandler.Create(WebhookAddressPolicy.Default, ConnectTimeout, resolve);
        handler.AutomaticDecompression = DecompressionMethods.All;
        handler.MaxResponseHeadersLength = 64;
        return handler;
    }

    /// <summary>What an exception from sending or reading means.</summary>
    public static ReplayFailure Classify(Exception exception)
    {
        for (Exception? inner = exception; inner is not null; inner = inner.InnerException)
        {
            switch (inner)
            {
                case PayloadTooLargeException or JsonException:
                    return ReplayFailure.Unreadable;
                case FenceRefusedException or System.Security.Authentication.AuthenticationException:
                    return ReplayFailure.Network;
                case TimeoutException:
                    return ReplayFailure.Timeout;
            }
        }

        return ReplayFailure.Network;
    }

    /// <summary>A GenAI client span, as Ask Pulse records its own calls; never the prompt, the output or the key.</summary>
    public static Activity? StartActivity(string provider, string model, int maxTokens)
    {
        var activity = Source.StartActivity($"chat {model}", ActivityKind.Client);
        activity?.SetTag("gen_ai.operation.name", "chat");
        activity?.SetTag("gen_ai.provider.name", provider);
        activity?.SetTag("gen_ai.request.model", model);
        activity?.SetTag("gen_ai.request.max_tokens", maxTokens);
        activity?.SetTag("pulse.replay", true);
        return activity;
    }

    public static ReplayCall Finish(Activity? activity, ReplayCall call)
    {
        if (activity is null)
        {
            return call;
        }

        if (call.Succeeded)
        {
            activity.SetTag("gen_ai.response.model", call.Model);
            activity.SetTag("gen_ai.usage.input_tokens", call.InputTokens);
            activity.SetTag("gen_ai.usage.output_tokens", call.OutputTokens);
            if (call.FinishReason is { } reason)
            {
                activity.SetTag("gen_ai.response.finish_reasons", new[] { reason });
            }
        }
        else
        {
            var type = ReplayCall.Name(call.Failure);
            activity.SetTag("error.type", type);
            activity.SetStatus(ActivityStatusCode.Error, type);
        }

        return call;
    }
}

/// <summary>Stops reading a response after <see cref="ReplayHttp.MaxResponseBytes"/>, however it is sent.</summary>
internal sealed class ResponseSizeLimit(long maxBytes) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var response = await base.SendAsync(request, cancellationToken);
        if (response.Content.Headers.ContentLength > maxBytes)
        {
            response.Dispose();
            throw new HttpRequestException(HttpRequestError.ConfigurationLimitExceeded, "The answer is larger than Replay reads.", new PayloadTooLargeException());
        }

        var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        var limited = new StreamContent(new LimitedReadStream(stream, maxBytes, ownsInner: true));
        foreach (var header in response.Content.Headers)
        {
            limited.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        response.Content = limited;
        return response;
    }
}

/// <summary>OpenAI's chat completions, at its public endpoint only.</summary>
internal sealed class OpenAiReplayClient(IHttpClientFactory httpClients, IOptions<ReplayOptions> options, TimeProvider time) : IReplayClient
{
    public static readonly Uri Endpoint = new("https://api.openai.com/v1/chat/completions");

    public string Provider => ReplayProviders.OpenAi;

    public async Task<ReplayCall> CallAsync(string apiKey, string model, ReplayPrompt prompt, int maxTokens, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint) { Content = new ByteArrayContent(Body(model, prompt, maxTokens)) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        request.Headers.UserAgent.ParseAdd(ReplayHttp.UserAgent);

        using var activity = ReplayHttp.StartActivity(Provider, model, maxTokens);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(options.Value.TimeoutSeconds));
        var started = time.GetTimestamp();
        ReplayCall Failed(ReplayFailure failure) => new(failure, null, null, null, null, null, time.GetElapsedTime(started).TotalMilliseconds);
        try
        {
            using var http = httpClients.CreateClient(ReplayHttp.ClientName);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (!response.IsSuccessStatusCode)
            {
                return ReplayHttp.Finish(activity, Failed(ReplayCall.FromStatus((int)response.StatusCode)));
            }

            await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: deadline.Token);
            var elapsed = time.GetElapsedTime(started).TotalMilliseconds;
            return ReplayHttp.Finish(activity, Read(document.RootElement, elapsed) ?? Failed(ReplayFailure.Unreadable));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return ReplayHttp.Finish(activity, Failed(ReplayFailure.Timeout));
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or IOException or PayloadTooLargeException)
        {
            return ReplayHttp.Finish(activity, Failed(ReplayHttp.Classify(exception)));
        }
    }

    /// <summary>The request: the model, the turns with the system instructions first, and the token limit.</summary>
    internal static byte[] Body(string model, ReplayPrompt prompt, int maxTokens)
    {
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteString("model", model);
            json.WriteStartArray("messages");
            if (prompt.System is { } system)
            {
                Turn(json, "system", system);
            }

            foreach (var message in prompt.Messages)
            {
                Turn(json, message.Role, message.Text);
            }

            json.WriteEndArray();
            json.WriteNumber("max_completion_tokens", maxTokens);
            json.WriteEndObject();
        }

        return buffer.ToArray();
    }

    private static void Turn(Utf8JsonWriter json, string role, string text)
    {
        json.WriteStartObject();
        json.WriteString("role", role);
        json.WriteString("content", text);
        json.WriteEndObject();
    }

    private static ReplayCall? Read(JsonElement root, double elapsedMs)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("choices", out var choices)
            || choices.ValueKind != JsonValueKind.Array
            || choices.GetArrayLength() == 0)
        {
            return null;
        }

        var choice = choices[0];
        string? output = null;
        if (choice.TryGetProperty("message", out var message) && message.TryGetProperty("content", out var content)
            && content.ValueKind == JsonValueKind.String)
        {
            output = content.GetString();
        }

        long? Tokens(string name) =>
            root.TryGetProperty("usage", out var usage) && usage.TryGetProperty(name, out var value) && value.TryGetInt64(out var count)
                ? count
                : null;

        return new ReplayCall(
            ReplayFailure.None,
            output,
            Tokens("prompt_tokens"),
            Tokens("completion_tokens"),
            root.TryGetProperty("model", out var model) && model.ValueKind == JsonValueKind.String ? model.GetString() : null,
            choice.TryGetProperty("finish_reason", out var reason) && reason.ValueKind == JsonValueKind.String ? reason.GetString() : null,
            elapsedMs);
    }
}

/// <summary>Anthropic's Messages API through the official SDK, at its public base URL only.</summary>
internal sealed class AnthropicReplayClient(IHttpClientFactory httpClients, IOptions<ReplayOptions> options, TimeProvider time) : IReplayClient
{
    public const string BaseUrl = "https://api.anthropic.com";

    public string Provider => ReplayProviders.Anthropic;

    public async Task<ReplayCall> CallAsync(string apiKey, string model, ReplayPrompt prompt, int maxTokens, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        var timeout = TimeSpan.FromSeconds(options.Value.TimeoutSeconds);
        using var client = new AnthropicClient
        {
            ApiKey = apiKey,
            BaseUrl = BaseUrl,
            HttpClient = httpClients.CreateClient(ReplayHttp.ClientName),
            Timeout = timeout,
            MaxRetries = 0,
        };

        List<MessageParam> messages = [.. prompt.Messages.Select(Turn)];
        var parameters = prompt.System is { } system
            ? new MessageCreateParams { Model = model, MaxTokens = maxTokens, System = system, Messages = messages }
            : new MessageCreateParams { Model = model, MaxTokens = maxTokens, Messages = messages };

        using var activity = ReplayHttp.StartActivity(Provider, model, maxTokens);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        var started = time.GetTimestamp();
        ReplayCall Failed(ReplayFailure failure) => new(failure, null, null, null, null, null, time.GetElapsedTime(started).TotalMilliseconds);
        Message message;
        try
        {
            message = await client.Messages.Create(parameters, deadline.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return ReplayHttp.Finish(activity, Failed(ReplayFailure.Timeout));
        }
        catch (AnthropicException exception)
        {
            return ReplayHttp.Finish(activity, Failed(Classify(exception)));
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or IOException or PayloadTooLargeException)
        {
            return ReplayHttp.Finish(activity, Failed(ReplayHttp.Classify(exception)));
        }

        var text = new StringBuilder();
        foreach (var block in message.Content)
        {
            if (block.TryPickText(out var part))
            {
                text.Append(part.Text);
            }
        }

        return ReplayHttp.Finish(activity, new ReplayCall(
            ReplayFailure.None,
            text.Length > 0 ? text.ToString() : null,
            message.Usage.InputTokens,
            message.Usage.OutputTokens,
            message.Model.Raw(),
            message.StopReason?.Raw(),
            time.GetElapsedTime(started).TotalMilliseconds));
    }

    private static MessageParam Turn(ReplayMessage message) => message.Role == ReplayMessage.Assistant
        ? new AssistantMessageParam { Content = message.Text }
        : new UserMessageParam { Content = message.Text };

    private static ReplayFailure Classify(AnthropicException exception) => exception switch
    {
        AnthropicUnauthorizedException or AnthropicForbiddenException => ReplayFailure.KeyRejected,
        AnthropicBadRequestException or AnthropicNotFoundException or AnthropicUnprocessableEntityException => ReplayFailure.Refused,
        AnthropicRateLimitException => ReplayFailure.RateLimited,
        AnthropicRequestTimeoutException or AnthropicGatewayTimeoutException => ReplayFailure.Timeout,
        AnthropicIOException => ReplayHttp.Classify(exception),
        AnthropicInvalidDataException => ReplayFailure.Unreadable,
        _ => ReplayFailure.ProviderError,
    };
}
