using System.Text.Json;
using System.Text.Json.Nodes;

namespace Pulse.Core.Otlp;

/// <summary>
/// The Vercel AI SDK before version 7, and its <c>LegacyOpenTelemetry</c> since,
/// describe a span with <c>ai.*</c> attributes and only a few <c>gen_ai.*</c> ones.
/// This rewrites such a span with the GenAI conventions, so that
/// <see cref="GenAiSpans"/> reads it like any other (docs/decisions/0056).
/// </summary>
internal static class AiSdkSpans
{
    private const string OperationKey = "ai.operationId";
    private const string HeadersPrefix = "ai.request.headers.";

    // Replaced by their gen_ai equivalents, or left out: a vector says nothing to a reader.
    private static readonly HashSet<string> Rewritten = new(StringComparer.Ordinal)
    {
        "ai.prompt", "ai.prompt.messages", "ai.response.text", "ai.response.object", "ai.response.toolCalls",
        "ai.toolCall.args", "ai.toolCall.result", "ai.value", "ai.values", "ai.embedding", "ai.embeddings",
        "gen_ai.system", "gen_ai.provider.name",
    };

    /// <summary>The span with the conventions' names, or the same span when the AI SDK did not write it this way.</summary>
    public static OtlpSpan Translate(OtlpSpan span)
    {
        var attributes = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
        foreach (var attribute in span.Attributes)
        {
            attributes.TryAdd(attribute.Key, attribute.Value);
        }

        if (Text(attributes, OperationKey) is not { } id || !id.StartsWith("ai.", StringComparison.Ordinal))
        {
            return span;
        }

        var result = new List<OtlpKeyValue>(attributes.Count + 8);
        void Set(string key, JsonNode? value)
        {
            if (value is not null && !attributes.ContainsKey(key))
            {
                result.Add(new OtlpKeyValue(key, value));
            }
        }

        foreach (var (key, value) in attributes)
        {
            // An app's own request headers can hold a key or a cookie.
            if (!Rewritten.Contains(key) && !key.StartsWith(HeadersPrefix, StringComparison.Ordinal))
            {
                result.Add(new OtlpKeyValue(key, value));
            }
        }

        if (id == "ai.toolCall")
        {
            Set("gen_ai.operation.name", "execute_tool");
            Set("gen_ai.tool.name", Copy(attributes, "ai.toolCall.name"));
            Set("gen_ai.tool.call.arguments", Copy(attributes, "ai.toolCall.args"));
            Set("gen_ai.tool.call.result", Copy(attributes, "ai.toolCall.result"));
            return span with { Attributes = result };
        }

        var embeds = id.StartsWith("ai.embed", StringComparison.Ordinal);
        if (id.EndsWith(".doGenerate", StringComparison.Ordinal) || id.EndsWith(".doStream", StringComparison.Ordinal) || id.EndsWith(".doEmbed", StringComparison.Ordinal))
        {
            Set("gen_ai.operation.name", embeds ? "embeddings" : "chat");
            Set("gen_ai.request.model", Copy(attributes, "ai.model.id"));
            Set("gen_ai.response.model", Copy(attributes, "ai.response.model"));
            if (Provider(Text(attributes, "gen_ai.system") ?? Text(attributes, "ai.model.provider")) is { } provider)
            {
                result.Add(new OtlpKeyValue("gen_ai.provider.name", provider));
            }

            Set("gen_ai.usage.input_tokens", Copy(attributes, "ai.usage.inputTokens", "ai.usage.promptTokens", "ai.usage.tokens"));
            Set("gen_ai.usage.output_tokens", Copy(attributes, "ai.usage.outputTokens", "ai.usage.completionTokens"));
            Set("gen_ai.usage.cache_read.input_tokens", Copy(attributes, "ai.usage.inputTokenDetails.cacheReadTokens", "ai.usage.cachedInputTokens"));
            Set("gen_ai.usage.cache_creation.input_tokens", Copy(attributes, "ai.usage.inputTokenDetails.cacheWriteTokens"));
        }
        else if (id is "ai.generateText" or "ai.streamText" or "ai.generateObject" or "ai.streamObject")
        {
            // The whole of generateText: the loop of model calls and tools. Its usage is their sum.
            Set("gen_ai.operation.name", "invoke_agent");
            Set("gen_ai.agent.name", Copy(attributes, "ai.telemetry.functionId"));
        }

        Set("gen_ai.input.messages", Copy(attributes, "ai.prompt.messages", "ai.prompt", "ai.values", "ai.value"));
        Set("gen_ai.output.messages", Answer(attributes));
        Set("user.id", Copy(attributes, "ai.telemetry.metadata.userId", "ai.settings.runtimeContext.userId"));
        Set("session.id", Copy(attributes, "ai.telemetry.metadata.sessionId", "ai.settings.runtimeContext.sessionId"));
        return span with { Attributes = result };
    }

    /// <summary>
    /// The provider without the API it was called through: <c>openai.chat</c> and
    /// <c>openai.responses</c> are both OpenAI, and are priced as such.
    /// </summary>
    private static string? Provider(string? value)
    {
        if (value is null)
        {
            return null;
        }

        var name = value.Split('.', 2)[0];
        return name.StartsWith("azure", StringComparison.OrdinalIgnoreCase) ? "openai" : name;
    }

    /// <summary>The answer as one assistant message, in the shape Pulse's SDKs record.</summary>
    private static JsonObject? Answer(Dictionary<string, JsonNode?> attributes)
    {
        var text = Text(attributes, "ai.response.text") ?? Text(attributes, "ai.response.object");
        var calls = new JsonArray();
        foreach (var call in Array(attributes, "ai.response.toolCalls"))
        {
            if (call is JsonObject item)
            {
                calls.Add(new JsonObject
                {
                    ["id"] = item["toolCallId"]?.DeepClone(),
                    ["name"] = item["toolName"]?.DeepClone(),
                    ["arguments"] = (item["input"] ?? item["args"])?.DeepClone(), // args before version 5
                });
            }
        }

        if (text is null && calls.Count == 0)
        {
            return null;
        }

        var message = new JsonObject { ["role"] = "assistant", ["content"] = text };
        if (calls.Count > 0)
        {
            message["tool_calls"] = calls;
        }

        return message;
    }

    private static JsonArray Array(Dictionary<string, JsonNode?> attributes, string key)
    {
        if (Text(attributes, key) is { } json)
        {
            try
            {
                return JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { MaxDepth = Ingest.IngestLimits.MaxJsonDepth }) as JsonArray ?? [];
            }
            catch (JsonException)
            {
                // Cut short by an exporter's length limit: the text of the answer still counts.
            }
        }

        return [];
    }

    private static JsonNode? Copy(Dictionary<string, JsonNode?> attributes, params ReadOnlySpan<string> keys)
    {
        foreach (var key in keys)
        {
            if (attributes.TryGetValue(key, out var value) && value is not null)
            {
                return value.DeepClone();
            }
        }

        return null;
    }

    private static string? Text(Dictionary<string, JsonNode?> attributes, string key) =>
        attributes.TryGetValue(key, out var value) && value?.GetValueKind() == JsonValueKind.String && value.GetValue<string>() is { Length: > 0 } text
            ? text
            : null;
}
