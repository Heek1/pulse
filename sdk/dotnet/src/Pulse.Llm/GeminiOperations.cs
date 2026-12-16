using System.Text.Json.Nodes;
using static Pulse.Llm.Fields;

namespace Pulse.Llm;

/// <summary>
/// <c>POST …/models/{model}:generateContent</c> and <c>:streamGenerateContent</c>: the
/// Gemini API and Vertex AI. The REST API accepts camelCase and snake_case names, so
/// requests are read in both.
/// </summary>
internal sealed class GeminiGenerate(bool streams) : Operation
{
    public static readonly GeminiGenerate Generate = new(streams: false);
    public static readonly GeminiGenerate StreamGenerate = new(streams: true);

    private const string ModelsSegment = "/models/";

    private static readonly KeyValuePair<string, string>[] Parameters =
    [
        new("temperature", "gen_ai.request.temperature"),
        new("topP", "gen_ai.request.top_p"),
        new("top_p", "gen_ai.request.top_p"),
        new("topK", "gen_ai.request.top_k"),
        new("top_k", "gen_ai.request.top_k"),
        new("maxOutputTokens", "gen_ai.request.max_tokens"),
        new("max_output_tokens", "gen_ai.request.max_tokens"),
        new("seed", "gen_ai.request.seed"),
    ];

    public override string Name => "generate_content";

    public override string Family => "google";

    public override bool AlwaysStreams => streams;

    public override void Request(PulseSpan span, JsonObject body, Uri uri)
    {
        // The model is in the path; the span keeps the id asked for, which Pulse prices.
        if (ModelOf(uri) is { } model)
        {
            span.Model = model;
        }

        Input(
            span,
            ("system", body["systemInstruction"] ?? body["system_instruction"]),
            ("contents", body["contents"]));
        Fields.Parameters(span, body["generationConfig"] ?? body["generation_config"], Parameters);
    }

    public override void Response(PulseSpan span, JsonNode response)
    {
        // The version that served the call is an attribute, not the span's model.
        Set(span, "gen_ai.response.model", Get(response, "modelVersion"));
        Set(span, "gen_ai.response.id", Get(response, "responseId"));
        Usage(span, Get(response, "usageMetadata"));
        var candidates = Items(Get(response, "candidates")).ToList();
        FinishReasons(span, candidates.Select(candidate => Get(candidate, "finishReason")));
        var texts = new List<string>();
        var calls = new List<Dictionary<string, object?>>();
        if (candidates.Count > 0)
        {
            Parts(candidates[0], texts, calls);
        }

        span.SetOutput(Message(Joined(texts), calls));
    }

    public override IStreamAccumulator? Stream() => new Accumulator();

    public override string? RequestedModel(JsonObject? body, Uri uri) => ModelOf(uri);

    /// <summary>The model is in the path, so a downgrade changes the address and leaves the body alone.</summary>
    public override bool Retarget(HttpRequestMessage request, JsonObject? body, string model)
    {
        var uri = request.RequestUri!;
        var path = uri.AbsolutePath;
        var start = path.LastIndexOf(ModelsSegment, StringComparison.Ordinal);
        var colon = path.LastIndexOf(':');
        if (start < 0 || colon < start)
        {
            return false;
        }

        var moved = path[..(start + ModelsSegment.Length)] + Uri.EscapeDataString(model) + path[colon..];
        request.RequestUri = new Uri(uri.GetLeftPart(UriPartial.Authority) + moved + uri.Query);
        return true;
    }

    /// <summary><c>gemini-2.5-flash</c> from <c>/v1beta/models/gemini-2.5-flash:generateContent</c>.</summary>
    internal static string? ModelOf(Uri uri)
    {
        var path = Uri.UnescapeDataString(uri.AbsolutePath);
        var start = path.LastIndexOf(ModelsSegment, StringComparison.Ordinal);
        var colon = path.LastIndexOf(':');
        if (start < 0 || colon < start)
        {
            return null;
        }

        var model = path[(start + ModelsSegment.Length)..colon];
        return model.Length == 0 ? null : model;
    }

    private static void Usage(PulseSpan span, JsonNode? usage)
    {
        var candidates = Int(Get(usage, "candidatesTokenCount"));
        var thoughts = Int(Get(usage, "thoughtsTokenCount"));
        // Thinking tokens are billed as output tokens.
        long? output = candidates is null && thoughts is null ? null : (candidates ?? 0) + (thoughts ?? 0);
        // Gemini's prompt count already includes what was read from the cache.
        span.SetUsage(Int(Get(usage, "promptTokenCount")), output);
        Cache(span, Get(usage, "cachedContentTokenCount"));
        SetInt(span, ReasoningTokens, Get(usage, "thoughtsTokenCount"));
    }

    /// <summary>The answer's text and function calls; thought summaries are left out.</summary>
    private static void Parts(JsonNode? candidate, List<string> texts, List<Dictionary<string, object?>> calls)
    {
        foreach (var part in Items(Get(candidate, "content", "parts")))
        {
            if (IsTrue(Get(part, "thought")))
            {
                continue;
            }

            if (Str(Get(part, "text")) is { } text)
            {
                texts.Add(text);
            }

            if (Get(part, "functionCall") is JsonObject call)
            {
                calls.Add(ToolCall(Get(call, "id"), Get(call, "name"), Get(call, "args")));
            }
        }
    }

    private sealed class Accumulator : IStreamAccumulator
    {
        private readonly List<string> _texts = [];
        private readonly List<Dictionary<string, object?>> _calls = [];
        private JsonNode? _usage;
        private JsonNode? _version;
        private JsonNode? _id;
        private JsonNode? _reason;

        public bool Done => _reason is not null;

        public void Add(JsonNode chunk)
        {
            _usage = Get(chunk, "usageMetadata") as JsonObject ?? _usage; // cumulative; the last one is complete
            _version = Str(Get(chunk, "modelVersion")) is null ? _version : Get(chunk, "modelVersion");
            _id = Str(Get(chunk, "responseId")) is null ? _id : Get(chunk, "responseId");
            var first = Items(Get(chunk, "candidates")).FirstOrDefault();
            if (first is not null)
            {
                _reason = Str(Get(first, "finishReason")) is null ? _reason : Get(first, "finishReason");
                Parts(first, _texts, _calls);
            }
        }

        public void Finish(PulseSpan span)
        {
            Set(span, "gen_ai.response.model", _version);
            Set(span, "gen_ai.response.id", _id);
            if (_usage is not null)
            {
                Usage(span, _usage);
            }

            FinishReasons(span, [_reason]);
            span.SetOutput(Message(Joined(_texts), _calls));
        }
    }
}
