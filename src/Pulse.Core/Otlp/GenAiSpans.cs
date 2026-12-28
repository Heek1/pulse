using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Pulse.Core.Ingest;

namespace Pulse.Core.Otlp;

/// <summary>
/// Turns an OTLP span into a Pulse span, reading the OpenTelemetry GenAI
/// semantic conventions (<c>gen_ai.*</c>) and the older names many
/// instrumentations still send (docs/decisions/0030). The result still goes
/// through <see cref="SpanBatchValidator"/>; this only maps, and drops values
/// that would make an otherwise good span invalid.
/// </summary>
public static class GenAiSpans
{
    /// <summary>Attribute that carries trace tags: a string array, or one comma-separated string.</summary>
    public const string TagsAttribute = "pulse.tags";

    // Attributes kept as content rather than as attributes.
    private static readonly string[] ContentKeys =
    [
        "gen_ai.input.messages", "gen_ai.output.messages", "gen_ai.system_instructions",
        "gen_ai.prompt", "gen_ai.completion", "gen_ai.tool.call.arguments", "gen_ai.tool.call.result",
    ];

    private static readonly string[] MetadataKeys =
    [
        "service.name", "service.version", "deployment.environment.name", "deployment.environment", "telemetry.sdk.language",
    ];

    private static readonly Dictionary<string, string> Providers = new(StringComparer.Ordinal)
    {
        ["gcp.gemini"] = "google",
        ["gcp.vertex_ai"] = "google",
        ["gcp.gen_ai"] = "google",
        ["vertex_ai"] = "google",
        ["gemini"] = "google",
        ["azure.ai.openai"] = "openai",
        ["az.ai.openai"] = "openai",
        ["mistral_ai"] = "mistral",
        ["mistralai"] = "mistral",
        ["x_ai"] = "xai",
        ["x-ai"] = "xai",
    };

    // Indexed message attributes, as OpenLLMetry writes them: gen_ai.prompt.0.content.
    private const int MaxIndexedMessages = 256;

    public static SpanRequest ToRequest(OtlpSpan span)
    {
        ArgumentNullException.ThrowIfNull(span);
        span = AiSdkSpans.Translate(span);
        var attributes = Index(span.Attributes);
        var operation = String(attributes, "gen_ai.operation.name");
        var provider = Provider(String(attributes, "gen_ai.provider.name") ?? String(attributes, "gen_ai.system"));
        var requested = Model(String(attributes, "gen_ai.request.model"));
        var model = Model(String(attributes, "gen_ai.response.model") ?? requested);
        (provider, model) = Resold(provider, model, requested);
        var kind = Kind(operation, provider, model, attributes);
        var name = Clean(span.Name, IngestLimits.MaxNameLength) ?? Clean(operation, IngestLimits.MaxNameLength) ?? "span";
        var (input, output) = Content(kind, attributes, span.Events);
        var failed = span.StatusCode == OtlpTraces.StatusError;

        // Only model calls are counted and priced. An agent's span repeats what the calls
        // under it used, so counting both would double the trace's tokens and cost.
        var called = kind == SpanKind.Llm;

        return new SpanRequest
        {
            TraceId = span.TraceId,
            SpanId = span.SpanId,
            ParentSpanId = span.ParentSpanId,
            Kind = SpanWireNames.Format(kind),
            Name = name,
            StartedAt = OtlpTraces.Time(span.StartTimeUnixNano),
            EndedAt = OtlpTraces.Time(span.EndTimeUnixNano),
            Status = SpanWireNames.Format(failed ? SpanStatus.Error : SpanStatus.Ok),
            ErrorMessage = failed ? ErrorMessage(span, attributes) : null,
            Provider = provider,
            Model = model,
            InputTokens = called ? Tokens(attributes, "gen_ai.usage.input_tokens", "gen_ai.usage.prompt_tokens") : null,
            OutputTokens = called ? Tokens(attributes, "gen_ai.usage.output_tokens", "gen_ai.usage.completion_tokens") : null,
            Input = Element(input),
            Output = Element(output),
            Attributes = Element(Remaining(span, attributes)),
            Trace = Trace(span, TraceName(kind, attributes) ?? name, attributes),
        };
    }

    private static SpanKind Kind(string? operation, string? provider, string? model, Dictionary<string, JsonNode?> attributes) => operation switch
    {
        "chat" or "text_completion" or "generate_content" or "embeddings" => SpanKind.Llm,
        "execute_tool" => SpanKind.Tool,
        "invoke_agent" or "create_agent" => SpanKind.Agent,
        _ when provider is not null && model is not null => SpanKind.Llm,
        _ when attributes.ContainsKey("db.system.name") || attributes.ContainsKey("db.system") => SpanKind.Retrieval,
        _ => SpanKind.Chain,
    };

    /// <summary>
    /// The name an agent was given. Some libraries call every root span
    /// <c>invoke_agent gpt-4.1</c>, which would name all their traces alike.
    /// </summary>
    private static string? TraceName(SpanKind kind, Dictionary<string, JsonNode?> attributes) =>
        kind == SpanKind.Agent ? Clean(String(attributes, "gen_ai.agent.name"), IngestLimits.MaxNameLength) : null;

    private static string? Provider(string? value)
    {
#pragma warning disable CA1308 // Provider names are lower-case, as in the price list.
        var provider = value?.Trim().ToLowerInvariant();
#pragma warning restore CA1308
        if (provider is null)
        {
            return null;
        }

        provider = Providers.GetValueOrDefault(provider, provider);
        return IsToken(provider, IngestLimits.MaxProviderLength) ? provider : null;
    }

    /// <summary>
    /// A gateway sells other providers' models under names such as <c>openai/gpt-5</c>.
    /// The name says whose model it is, and so whose price applies.
    /// </summary>
    private static (string? Provider, string? Model) Resold(string? provider, string? model, string? requested)
    {
        if (provider is not ("gateway" or "openrouter"))
        {
            return (provider, model);
        }

        var slash = model?.IndexOf('/', StringComparison.Ordinal) ?? -1;
        if (slash > 0)
        {
            return (Provider(model![..slash]), Model(model[(slash + 1)..]));
        }

        // The response can name the model alone.
        var owner = requested?.IndexOf('/', StringComparison.Ordinal) ?? -1;
        return owner > 0 ? (Provider(requested![..owner]), model) : (provider, model);
    }

    private static string? Model(string? value)
    {
        var model = value?.Trim();
        if (model is not null && model.StartsWith("models/", StringComparison.Ordinal))
        {
            model = model["models/".Length..];
        }

        return model is not null && IsToken(model, IngestLimits.MaxModelLength) ? model : null;
    }

    private static long? Tokens(Dictionary<string, JsonNode?> attributes, string key, string legacyKey)
    {
        var value = Number(attributes, key) ?? Number(attributes, legacyKey);
        return value is >= 0 ? Math.Min(value.Value, IngestLimits.MaxTokens) : null;
    }

    private static string? ErrorMessage(OtlpSpan span, Dictionary<string, JsonNode?> attributes)
    {
        if (span.StatusMessage is { Length: > 0 } message)
        {
            return message;
        }

        foreach (var spanEvent in span.Events)
        {
            if (spanEvent.Name == "exception" && String(Index(spanEvent.Attributes), "exception.message") is { } exception)
            {
                return exception;
            }
        }

        return String(attributes, "error.type");
    }

    // --- Content ----------------------------------------------------------------

    private static (JsonNode? Input, JsonNode? Output) Content(SpanKind kind, Dictionary<string, JsonNode?> attributes, IReadOnlyList<OtlpEvent> events)
    {
        if (kind == SpanKind.Tool)
        {
            return (Parsed(attributes, "gen_ai.tool.call.arguments"), Parsed(attributes, "gen_ai.tool.call.result"));
        }

        // Newer instrumentations may put messages on an event instead of the span.
        foreach (var spanEvent in events)
        {
            if (spanEvent.Name == "gen_ai.client.inference.operation.details")
            {
                foreach (var attribute in spanEvent.Attributes)
                {
                    attributes.TryAdd(attribute.Key, attribute.Value);
                }
            }
        }

        var input = Parsed(attributes, "gen_ai.input.messages") ?? Parsed(attributes, "gen_ai.prompt") ?? Indexed(attributes, "gen_ai.prompt.");
        var output = Parsed(attributes, "gen_ai.output.messages") ?? Parsed(attributes, "gen_ai.completion") ?? Indexed(attributes, "gen_ai.completion.");
        if (Parsed(attributes, "gen_ai.system_instructions") is { } instructions)
        {
            input = new JsonObject { ["system_instructions"] = instructions, ["messages"] = input };
        }

        // The older event-based conventions: one event per message.
        var messages = new JsonArray();
        var choices = new JsonArray();
        foreach (var spanEvent in events)
        {
            switch (spanEvent.Name)
            {
                case "gen_ai.system.message" or "gen_ai.user.message" or "gen_ai.assistant.message" or "gen_ai.tool.message":
                    var message = Object(spanEvent.Attributes);
                    message.TryAdd("role", spanEvent.Name["gen_ai.".Length..^".message".Length]);
                    messages.Add(message);
                    break;
                case "gen_ai.choice":
                    choices.Add(Object(spanEvent.Attributes));
                    break;
            }
        }

        input ??= messages.Count > 0 ? messages : null;
        output ??= choices.Count > 0 ? choices : null;
        return (input, output);
    }

    /// <summary>A content attribute; JSON sent as a string is read as JSON.</summary>
    private static JsonNode? Parsed(Dictionary<string, JsonNode?> attributes, string key)
    {
        if (!attributes.TryGetValue(key, out var value) || value is null)
        {
            return null;
        }

        if (value.GetValueKind() == JsonValueKind.String && value.GetValue<string>() is { } text)
        {
            var trimmed = text.TrimStart();
            if (trimmed.StartsWith('[') || trimmed.StartsWith('{'))
            {
                try
                {
                    return JsonNode.Parse(text, documentOptions: new JsonDocumentOptions { MaxDepth = IngestLimits.MaxJsonDepth });
                }
                catch (JsonException)
                {
                    // Not JSON after all: keep the text.
                }
            }
        }

        return value.DeepClone();
    }

    /// <summary>Messages written as <c>prefix.N.field</c> attributes, gathered into an array.</summary>
    private static JsonArray? Indexed(Dictionary<string, JsonNode?> attributes, string prefix)
    {
        var messages = new SortedDictionary<int, JsonObject>();
        foreach (var (key, value) in attributes)
        {
            if (!key.StartsWith(prefix, StringComparison.Ordinal))
            {
                continue;
            }

            var rest = key.AsSpan(prefix.Length);
            var dot = rest.IndexOf('.');
            if (dot <= 0 || !int.TryParse(rest[..dot], NumberStyles.None, CultureInfo.InvariantCulture, out var index) || index >= MaxIndexedMessages)
            {
                continue;
            }

            if (!messages.TryGetValue(index, out var message))
            {
                message = [];
                messages[index] = message;
            }

            message[rest[(dot + 1)..].ToString()] = value?.DeepClone();
        }

        return messages.Count == 0 ? null : [.. messages.Values];
    }

    private static bool IsContent(string key) =>
        ContentKeys.Contains(key, StringComparer.Ordinal)
        || IsIndexed(key, "gen_ai.prompt.")
        || IsIndexed(key, "gen_ai.completion.");

    /// <summary>
    /// A message attribute such as <c>gen_ai.prompt.0.content</c>: the prefix and then a
    /// message number. <c>gen_ai.prompt.name</c> and <c>gen_ai.prompt.version</c> say which
    /// prompt the call used (docs/decisions/0048), so they stay with the attributes.
    /// </summary>
    private static bool IsIndexed(string key, string prefix) =>
        key.Length > prefix.Length && key.StartsWith(prefix, StringComparison.Ordinal) && char.IsAsciiDigit(key[prefix.Length]);

    // --- Attributes and the trace ---------------------------------------------------

    /// <summary>The span's other attributes, with the service name, kept within the ingest limits.</summary>
    private static JsonObject? Remaining(OtlpSpan span, Dictionary<string, JsonNode?> attributes)
    {
        var remaining = new JsonObject();
        var bytes = 2;
        if (String(Index(span.Resource), "service.name") is { } service)
        {
            Add(remaining, "service.name", JsonValue.Create(service), ref bytes);
        }

        foreach (var attribute in span.Attributes)
        {
            if (!IsContent(attribute.Key) && !remaining.ContainsKey(attribute.Key))
            {
                Add(remaining, attribute.Key, attribute.Value, ref bytes);
            }
        }

        return remaining.Count == 0 ? null : remaining;
    }

    private static TraceRequest? Trace(OtlpSpan span, string name, Dictionary<string, JsonNode?> attributes)
    {
        var root = span.ParentSpanId is null;
        var userRef = Clean(String(attributes, "user.id") ?? String(attributes, "enduser.id"), IngestLimits.MaxRefLength);
        var sessionRef = Clean(String(attributes, "session.id") ?? String(attributes, "gen_ai.conversation.id"), IngestLimits.MaxRefLength);
        var tags = Tags(attributes.GetValueOrDefault(TagsAttribute));
        if (!root && userRef is null && sessionRef is null && tags.Count == 0)
        {
            return null;
        }

        JsonObject? metadata = null;
        if (root)
        {
            var resource = Index(span.Resource);
            var bytes = 2;
            metadata = [];
            foreach (var key in MetadataKeys)
            {
                if (resource.TryGetValue(key, out var value) && value is not null && !metadata.ContainsKey(key))
                {
                    Add(metadata, key, value, ref bytes, IngestLimits.MaxMetadataBytes);
                }
            }
        }

        // Only the root span names the trace; others add who and which session.
        return new TraceRequest
        {
            Name = root ? name : null,
            UserRef = userRef,
            SessionRef = sessionRef,
            Tags = tags,
            Metadata = metadata is { Count: > 0 } ? Element(metadata) : null,
        };
    }

    private static List<string?> Tags(JsonNode? value)
    {
        IEnumerable<string?> given = value switch
        {
            JsonArray array => array.Select(item => item?.GetValueKind() == JsonValueKind.String ? item.GetValue<string>() : null),
            JsonValue text when text.GetValueKind() == JsonValueKind.String => text.GetValue<string>().Split(','),
            _ => [],
        };

        var tags = new List<string?>();
        foreach (var tag in given)
        {
            if (Clean(tag, IngestLimits.MaxTagLength) is { } clean && !tags.Contains(clean) && tags.Count < IngestLimits.MaxTags)
            {
                tags.Add(clean);
            }
        }

        return tags;
    }

    /// <summary>Adds a property if it keeps the object within the attribute limits.</summary>
    private static void Add(JsonObject target, string key, JsonNode? value, ref int bytes, int maxBytes = IngestLimits.MaxAttributesBytes)
    {
        if (target.Count >= IngestLimits.MaxAttributes)
        {
            return;
        }

        var size = Encoding.UTF8.GetByteCount(key) + Encoding.UTF8.GetByteCount(value?.ToJsonString() ?? "null") + 8;
        if (bytes + size > maxBytes)
        {
            return;
        }

        bytes += size;
        target[key] = value?.DeepClone();
    }

    // --- Helpers ------------------------------------------------------------------

    private static Dictionary<string, JsonNode?> Index(IReadOnlyList<OtlpKeyValue> attributes)
    {
        var index = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
        foreach (var attribute in attributes)
        {
            index.TryAdd(attribute.Key, attribute.Value);
        }

        return index;
    }

    private static JsonObject Object(IReadOnlyList<OtlpKeyValue> attributes)
    {
        var result = new JsonObject();
        foreach (var attribute in attributes)
        {
            if (!result.ContainsKey(attribute.Key))
            {
                result[attribute.Key] = attribute.Value?.DeepClone();
            }
        }

        return result;
    }

    private static string? String(Dictionary<string, JsonNode?> attributes, string key) =>
        attributes.TryGetValue(key, out var value) && value?.GetValueKind() == JsonValueKind.String
            ? value.GetValue<string>() is { Length: > 0 } text ? text : null
            : null;

    private static long? Number(Dictionary<string, JsonNode?> attributes, string key)
    {
        if (!attributes.TryGetValue(key, out var value) || value is not JsonValue number)
        {
            return null;
        }

        return number.GetValueKind() switch
        {
            JsonValueKind.Number when number.TryGetValue<long>(out var whole) => whole,
            JsonValueKind.Number when number.TryGetValue<double>(out var real) && double.IsFinite(real) && real is >= long.MinValue and <= long.MaxValue => (long)real,
            JsonValueKind.String when long.TryParse(number.GetValue<string>(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsed) => parsed,
            _ => null,
        };
    }

    /// <summary>Text the validator accepts: trimmed, no control characters, within the length.</summary>
    private static string? Clean(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var builder = new StringBuilder(Math.Min(value.Length, maxLength));
        foreach (var c in value.Trim())
        {
            if (builder.Length == maxLength)
            {
                break;
            }

            builder.Append(char.IsControl(c) ? ' ' : c);
        }

        if (builder.Length > 0 && char.IsHighSurrogate(builder[^1]))
        {
            builder.Length--;
        }

        var clean = builder.ToString().Trim();
        return clean.Length == 0 ? null : clean;
    }

    private static bool IsToken(string value, int maxLength) =>
        value.Length > 0 && value.Length <= maxLength && value.All(c => c is >= '!' and <= '~');

    private static JsonElement? Element(JsonNode? node)
    {
        if (node is null)
        {
            return null;
        }

        using var document = JsonDocument.Parse(node.ToJsonString());
        return document.RootElement.Clone();
    }
}
