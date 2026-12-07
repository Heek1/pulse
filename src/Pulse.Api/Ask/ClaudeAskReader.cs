using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Anthropic;
using Anthropic.Exceptions;
using Anthropic.Models.Beta;
using Anthropic.Models.Beta.Messages;
using Microsoft.Extensions.Options;
using Pulse.Core.Ask;
using Pulse.Hosting.Telemetry;

namespace Pulse.Api.Ask;

/// <summary>How a model's reading of a question went.</summary>
public enum AskOutcome
{
    /// <summary>The model answered with JSON; it still has to pass <see cref="AskRules.Validate"/>.</summary>
    Read,

    /// <summary>The model declined the question.</summary>
    Declined,

    /// <summary>The model's answer was not JSON, or the call failed or timed out.</summary>
    Failed,
}

/// <summary>A model's answer to one question.</summary>
public sealed record AskReading(AskOutcome Outcome, JsonElement Answer)
{
    public static AskReading Declined { get; } = new(AskOutcome.Declined, default);

    public static AskReading Failed { get; } = new(AskOutcome.Failed, default);
}

/// <summary>Reads Ask Pulse questions with a model (docs/decisions/0029).</summary>
public interface IAskReader
{
    /// <summary>The model that reads questions, or <see langword="null"/> when there is none.</summary>
    string? Model { get; }

    /// <summary>
    /// Asks the model to turn a question into a query. Only the question and the
    /// models Pulse has prices for are sent, never trace content.
    /// </summary>
    Task<AskReading> ReadAsync(string question, IReadOnlyList<(string Provider, string Model)> models, CancellationToken cancellationToken);
}

/// <summary>Reads questions with Claude through the Messages API, with structured output.</summary>
internal sealed partial class ClaudeAskReader : IAskReader, IDisposable
{
    public const string HttpClientName = "pulse-ask";

    // Thinking counts towards it; a query is a few hundred tokens.
    private const int MaxTokens = 8192;

    private static readonly Dictionary<string, JsonElement> Schema =
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(AskPrompt.OutputSchema)!;

    private readonly AskOptions _options;
    private readonly AnthropicClient? _client;
    private readonly ILogger<ClaudeAskReader> _logger;

    public ClaudeAskReader(IOptions<AskOptions> options, IHttpClientFactory httpClients, ILogger<ClaudeAskReader> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(httpClients);
        _options = options.Value;
        _logger = logger;
        if (_options.Enabled)
        {
            _client = new AnthropicClient
            {
                ApiKey = _options.AnthropicApiKey!,
                HttpClient = httpClients.CreateClient(HttpClientName),
                Timeout = TimeSpan.FromSeconds(_options.TimeoutSeconds),
                MaxRetries = 1,
            };
        }
    }

    public string? Model => _client is null ? null : _options.Model;

    public void Dispose() => _client?.Dispose();

    public async Task<AskReading> ReadAsync(
        string question, IReadOnlyList<(string Provider, string Model)> models, CancellationToken cancellationToken)
    {
        if (_client is null)
        {
            return AskReading.Failed;
        }

        var parameters = new MessageCreateParams
        {
            Model = _options.Model,
            MaxTokens = MaxTokens,
            System = AskPrompt.System(models),
            Messages = [new BetaUserMessageParam { Content = AskPrompt.Question(question) }],
            OutputConfig = new BetaOutputConfig
            {
                Effort = _options.Effort,
                Format = new BetaJsonOutputFormat { Schema = Schema },
            },
            Betas = _options.RefusalFallback ? [AnthropicBeta.ServerSideFallback2026_07_01] : null,
            Fallbacks = _options.RefusalFallback ? (BetaFallbacksParam)new Default() : null,
        };

        // A GenAI client span (OpenTelemetry semantic conventions), so a Pulse that observes
        // itself shows this call with its tokens and cost. Never the question: it is the user's text.
        using var activity = PulseTelemetry.Source.StartActivity($"chat {_options.Model}", ActivityKind.Client);
        activity?.SetTag("gen_ai.operation.name", "chat");
        activity?.SetTag("gen_ai.provider.name", "anthropic");
        activity?.SetTag("gen_ai.request.model", _options.Model);
        activity?.SetTag("gen_ai.request.max_tokens", MaxTokens);

        // The SDK's timeout is per attempt; this one bounds the whole question, retry included.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(_options.TimeoutSeconds));
        BetaMessage message;
        try
        {
            message = await _client.Beta.Messages.Create(parameters, deadline.Token);
        }
        catch (AnthropicException exception)
        {
            Fail(activity, exception.GetType().Name);
            LogFailed(_logger, exception.GetType().Name);
            return AskReading.Failed;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            Fail(activity, "timeout");
            LogFailed(_logger, "timeout");
            return AskReading.Failed;
        }

        if (activity is not null)
        {
            activity.SetTag("gen_ai.response.id", message.ID);
            activity.SetTag("gen_ai.response.model", message.Model.Raw());
            activity.SetTag("gen_ai.usage.input_tokens", message.Usage.InputTokens);
            activity.SetTag("gen_ai.usage.output_tokens", message.Usage.OutputTokens);
            if (message.StopReason is { } stopReason)
            {
                activity.SetTag("gen_ai.response.finish_reasons", new[] { stopReason.Raw() });
            }
        }

        if (message.StopReason == BetaStopReason.Refusal)
        {
            return AskReading.Declined;
        }

        if (message.StopReason != BetaStopReason.EndTurn)
        {
            LogFailed(_logger, "stopped early");
            return AskReading.Failed;
        }

        var text = new StringBuilder();
        foreach (var block in message.Content)
        {
            if (block.TryPickText(out var part))
            {
                text.Append(part.Text);
            }
        }

        try
        {
            using var document = JsonDocument.Parse(text.ToString());
            return new AskReading(AskOutcome.Read, document.RootElement.Clone());
        }
        catch (JsonException)
        {
            LogFailed(_logger, "not_json");
            return AskReading.Failed;
        }
    }

    private static void Fail(Activity? activity, string errorType)
    {
        activity?.SetTag("error.type", errorType);
        activity?.SetStatus(ActivityStatusCode.Error, errorType);
    }

    // The question is never logged: it is the user's own text.
    [LoggerMessage(Level = LogLevel.Warning, Message = "Ask Pulse's model did not read a question ({Reason}).")]
    private static partial void LogFailed(ILogger logger, string reason);
}
