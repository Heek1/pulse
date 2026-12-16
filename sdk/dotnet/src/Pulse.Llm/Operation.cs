using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Pulse.Llm;

/// <summary>Collects the chunks of one streamed response.</summary>
internal interface IStreamAccumulator
{
    /// <summary>Whether the provider said the response is complete, such as with Anthropic's <c>message_stop</c>.</summary>
    bool Done { get; }

    void Add(JsonNode chunk);

    void Finish(PulseSpan span);
}

/// <summary>How to record one provider endpoint: what to read from its request and its response.</summary>
internal abstract class Operation
{
    /// <summary>The OpenTelemetry GenAI operation name: <c>chat</c>, <c>embeddings</c> or <c>generate_content</c>.</summary>
    public abstract string Name { get; }

    /// <summary>The API family, and the provider when the host names nobody else: <c>openai</c>, <c>anthropic</c> or <c>google</c>.</summary>
    public abstract string Family { get; }

    /// <summary>Whether the response streams even when it is not server-sent events (Gemini's streamed JSON array).</summary>
    public virtual bool AlwaysStreams => false;

    public abstract void Request(PulseSpan span, JsonObject body, Uri uri);

    public abstract void Response(PulseSpan span, JsonNode response);

    /// <summary>An accumulator for a streamed response; <see langword="null"/> if the endpoint never streams.</summary>
    public virtual IStreamAccumulator? Stream() => null;

    /// <summary>The model the request asks for: the body's <c>model</c>, unless the endpoint names it elsewhere.</summary>
    public virtual string? RequestedModel(JsonObject? body, Uri uri) => Fields.Str(body?["model"]);

    /// <summary>
    /// Points <paramref name="request"/> at <paramref name="model"/> instead, for a Budget Guard
    /// downgrade: the body's <c>model</c> by default. <paramref name="body"/> is the request's
    /// parsed body; <see langword="false"/> when the request cannot be changed.
    /// </summary>
    public virtual bool Retarget(HttpRequestMessage request, JsonObject? body, string model)
    {
        if (body is null || request.Content is null)
        {
            return false;
        }

        body["model"] = model;
        request.Content = ModelCall.Replacement(request.Content, Encoding.UTF8.GetBytes(body.ToJsonString(Wire.Compact)));
        return true;
    }
}

/// <summary>
/// Reading provider JSON by property name only, so the mappings work across API
/// versions that add fields; anything missing is simply not recorded. Outputs use one
/// provider-neutral shape, the same as the Python and TypeScript SDKs':
/// <c>{ role: "assistant", content: "...", tool_calls: [{ id, name, arguments }] }</c>.
/// </summary>
internal static class Fields
{
    public const string CacheRead = "gen_ai.usage.cache_read.input_tokens";
    public const string CacheWrite = "gen_ai.usage.cache_creation.input_tokens";
    public const string CacheWriteLong = "pulse.usage.cache_creation.long_input_tokens";
    public const string ReasoningTokens = "pulse.usage.reasoning_tokens";

    /// <summary>Larger JSON is not read.</summary>
    public const int MaxJsonBytes = 16 * 1024 * 1024;

    /// <summary>UTF-8 JSON; <see langword="null"/> if it is empty, too large or not JSON.</summary>
    public static JsonNode? Parse(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith("﻿"u8))
        {
            bytes = bytes[3..];
        }

        if (bytes.IsEmpty || bytes.Length > MaxJsonBytes)
        {
            return null;
        }

        try
        {
            return JsonNode.Parse(bytes);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static JsonNode? Get(JsonNode? node, string name) =>
        node is JsonObject properties && properties.TryGetPropertyValue(name, out var value) ? value : null;

    public static JsonNode? Get(JsonNode? node, string first, string second) => Get(Get(node, first), second);

    public static JsonNode? Get(JsonNode? node, string first, string second, string third) => Get(Get(Get(node, first), second), third);

    public static IEnumerable<JsonNode?> Items(JsonNode? node) => node as JsonArray ?? [];

    /// <summary>A whole number; <see langword="null"/> for anything else.</summary>
    public static long? Int(JsonNode? node) =>
        node is JsonValue value && value.GetValueKind() == JsonValueKind.Number && value.TryGetValue<long>(out var number) ? number : null;

    /// <summary>Non-empty text; <see langword="null"/> for anything else.</summary>
    public static string? Str(JsonNode? node) =>
        node is JsonValue value && value.GetValueKind() == JsonValueKind.String && value.GetValue<string>() is { Length: > 0 } text ? text : null;

    public static bool IsTrue(JsonNode? node) => node is JsonValue value && value.GetValueKind() == JsonValueKind.True;

    /// <summary>Sets a scalar attribute; objects, arrays and nulls are left out.</summary>
    public static void Set(PulseSpan span, string key, JsonNode? node)
    {
        if (node is not JsonValue value)
        {
            return;
        }

        switch (value.GetValueKind())
        {
            case JsonValueKind.True:
                span.SetAttribute(key, true);
                break;
            case JsonValueKind.False:
                span.SetAttribute(key, false);
                break;
            case JsonValueKind.Number when value.TryGetValue<long>(out var whole):
                span.SetAttribute(key, whole);
                break;
            case JsonValueKind.Number when value.TryGetValue<double>(out var number):
                span.SetAttribute(key, number);
                break;
            case JsonValueKind.String:
                span.SetAttribute(key, value.GetValue<string>());
                break;
        }
    }

    public static void SetInt(PulseSpan span, string key, JsonNode? node)
    {
        if (Int(node) is { } number)
        {
            span.SetAttribute(key, number);
        }
    }

    /// <summary>Request parameters recorded as OpenTelemetry GenAI attributes.</summary>
    public static void Parameters(PulseSpan span, JsonNode? source, IEnumerable<KeyValuePair<string, string>> names)
    {
        foreach (var (key, attribute) in names)
        {
            Set(span, attribute, Get(source, key));
        }
    }

    public static void Model(PulseSpan span, JsonNode? node)
    {
        if (Str(node) is { } model)
        {
            span.Model = model;
        }
    }

    /// <summary>Prompt-cache counts, each a part of the span's input tokens; Pulse prices them at the cache rates.</summary>
    public static void Cache(PulseSpan span, JsonNode? read, JsonNode? written = null, JsonNode? writtenLong = null)
    {
        SetInt(span, CacheRead, read);
        SetInt(span, CacheWrite, written);
        SetInt(span, CacheWriteLong, writtenLong);
    }

    public static void FinishReasons(PulseSpan span, IEnumerable<JsonNode?> reasons)
    {
        var names = reasons.Select(Str).OfType<string>().ToList();
        if (names.Count > 0)
        {
            span.SetAttribute("gen_ai.response.finish_reasons", string.Join(',', names));
        }
    }

    /// <summary>Records the entries that are present as the input, such as <c>{ system, messages }</c>; nothing if none is.</summary>
    public static void Input(PulseSpan span, params (string Name, JsonNode? Value)[] entries)
    {
        var present = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (name, value) in entries)
        {
            if (value is not null)
            {
                present[name] = value;
            }
        }

        if (present.Count > 0)
        {
            span.SetInput(present);
        }
    }

    public static Dictionary<string, object?> ToolCall(object? id, object? name, object? arguments) =>
        new(StringComparer.Ordinal) { ["id"] = id, ["name"] = name, ["arguments"] = arguments };

    public static Dictionary<string, object?> Message(string? content, List<Dictionary<string, object?>> toolCalls)
    {
        var message = new Dictionary<string, object?>(StringComparer.Ordinal) { ["role"] = "assistant", ["content"] = content };
        if (toolCalls.Count > 0)
        {
            message["tool_calls"] = toolCalls;
        }

        return message;
    }

    /// <summary>Records one message as it is, or several as a list.</summary>
    public static void Output(PulseSpan span, List<Dictionary<string, object?>> messages)
    {
        if (messages.Count > 0)
        {
            span.SetOutput(messages.Count == 1 ? messages[0] : messages);
        }
    }

    /// <summary>Streamed tool arguments arrive as JSON fragments; the text is kept if they do not parse.</summary>
    public static JsonNode? ParseArguments(string raw)
    {
        if (raw.Length == 0)
        {
            return new JsonObject();
        }

        try
        {
            return JsonNode.Parse(raw);
        }
        catch (JsonException)
        {
            return JsonValue.Create(raw);
        }
    }

    public static string? Joined(IEnumerable<string> parts)
    {
        var text = string.Concat(parts);
        return text.Length == 0 ? null : text;
    }
}
