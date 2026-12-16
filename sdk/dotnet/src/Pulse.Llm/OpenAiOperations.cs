using System.Text;
using System.Text.Json.Nodes;
using static Pulse.Llm.Fields;

namespace Pulse.Llm;

/// <summary>What OpenAI and OpenAI-compatible APIs share.</summary>
internal static class OpenAi
{
    public static readonly KeyValuePair<string, string>[] Parameters =
    [
        new("temperature", "gen_ai.request.temperature"),
        new("top_p", "gen_ai.request.top_p"),
        new("max_tokens", "gen_ai.request.max_tokens"),
        new("max_completion_tokens", "gen_ai.request.max_tokens"),
        new("max_output_tokens", "gen_ai.request.max_tokens"),
        new("presence_penalty", "gen_ai.request.presence_penalty"),
        new("frequency_penalty", "gen_ai.request.frequency_penalty"),
        new("seed", "gen_ai.request.seed"),
    ];

    /// <summary>OpenAI counts cached tokens inside its input count, as the attributes expect.</summary>
    public static void Cache(PulseSpan span, JsonNode? details) =>
        Fields.Cache(span, Get(details, "cached_tokens"), Get(details, "cache_write_tokens"), Get(details, "cache_write_tokens_details", "ttl_12h_tokens"));

    public static void ChatUsage(PulseSpan span, JsonNode? usage)
    {
        span.SetUsage(Int(Get(usage, "prompt_tokens")), Int(Get(usage, "completion_tokens")));
        Cache(span, Get(usage, "prompt_tokens_details"));
        SetInt(span, ReasoningTokens, Get(usage, "completion_tokens_details", "reasoning_tokens"));
    }
}

/// <summary><c>POST …/chat/completions</c>.</summary>
internal sealed class OpenAiChat : Operation
{
    public static readonly OpenAiChat Instance = new();

    public override string Name => "chat";

    public override string Family => "openai";

    public override void Request(PulseSpan span, JsonObject body, Uri uri)
    {
        Model(span, body["model"]);
        Input(span, ("messages", body["messages"]));
        Parameters(span, body, OpenAi.Parameters);
    }

    public override void Response(PulseSpan span, JsonNode response)
    {
        Model(span, Get(response, "model"));
        Set(span, "gen_ai.response.id", Get(response, "id"));
        OpenAi.ChatUsage(span, Get(response, "usage"));
        var choices = Items(Get(response, "choices")).ToList();
        FinishReasons(span, choices.Select(choice => Get(choice, "finish_reason")));
        var messages = choices.Select(choice =>
        {
            var reply = Get(choice, "message");
            var calls = Items(Get(reply, "tool_calls"))
                .Select(call => ToolCall(Get(call, "id"), Get(call, "function", "name"), Get(call, "function", "arguments")))
                .ToList();
            return Message(Str(Get(reply, "content")) ?? Str(Get(reply, "refusal")), calls);
        }).ToList();
        Output(span, messages);
    }

    public override IStreamAccumulator Stream() => new Accumulator();

    private sealed class Accumulator : IStreamAccumulator
    {
        private readonly SortedDictionary<long, Choice> _choices = [];
        private JsonNode? _model;
        private JsonNode? _id;
        private JsonNode? _usage;

        public bool Done => false; // the stream ends with data: [DONE]

        public void Add(JsonNode chunk)
        {
            _model = Str(Get(chunk, "model")) is null ? _model : Get(chunk, "model");
            _id = Str(Get(chunk, "id")) is null ? _id : Get(chunk, "id");
            _usage = Get(chunk, "usage") as JsonObject ?? _usage; // the last chunk, when include_usage is set
            foreach (var choice in Items(Get(chunk, "choices")))
            {
                var index = Int(Get(choice, "index")) ?? 0;
                if (!_choices.TryGetValue(index, out var state))
                {
                    state = new Choice();
                    _choices[index] = state;
                }

                var delta = Get(choice, "delta");
                state.Text.Append(Str(Get(delta, "content")));
                foreach (var call in Items(Get(delta, "tool_calls")))
                {
                    var position = Int(Get(call, "index")) ?? 0;
                    if (!state.Tools.TryGetValue(position, out var tool))
                    {
                        tool = new Tool();
                        state.Tools[position] = tool;
                    }

                    tool.Id = Str(Get(call, "id")) ?? tool.Id;
                    tool.Name.Append(Str(Get(call, "function", "name")));
                    tool.Arguments.Append(Str(Get(call, "function", "arguments")));
                }

                state.Finish = Get(choice, "finish_reason") is { } finish && Str(finish) is not null ? finish : state.Finish;
            }
        }

        public void Finish(PulseSpan span)
        {
            Model(span, _model);
            Set(span, "gen_ai.response.id", _id);
            if (_usage is not null)
            {
                OpenAi.ChatUsage(span, _usage);
            }

            FinishReasons(span, _choices.Values.Select(state => state.Finish));
            Output(span, [.. _choices.Values.Select(state => Message(
                state.Text.Length == 0 ? null : state.Text.ToString(),
                [.. state.Tools.Values.Select(tool => ToolCall(tool.Id, tool.Name.ToString(), tool.Arguments.ToString()))]))]);
        }

        private sealed class Choice
        {
            public StringBuilder Text { get; } = new();
            public SortedDictionary<long, Tool> Tools { get; } = [];
            public JsonNode? Finish { get; set; }
        }

        private sealed class Tool
        {
            public string? Id { get; set; }
            public StringBuilder Name { get; } = new();
            public StringBuilder Arguments { get; } = new();
        }
    }
}

/// <summary><c>POST …/responses</c>.</summary>
internal sealed class OpenAiResponses : Operation
{
    public static readonly OpenAiResponses Instance = new();

    public override string Name => "chat";

    public override string Family => "openai";

    public override void Request(PulseSpan span, JsonObject body, Uri uri)
    {
        Model(span, body["model"]);
        Input(span, ("instructions", body["instructions"]), ("input", body["input"]));
        Parameters(span, body, OpenAi.Parameters);
    }

    public override void Response(PulseSpan span, JsonNode response)
    {
        Model(span, Get(response, "model"));
        Set(span, "gen_ai.response.id", Get(response, "id"));
        var usage = Get(response, "usage");
        span.SetUsage(Int(Get(usage, "input_tokens")), Int(Get(usage, "output_tokens")));
        OpenAi.Cache(span, Get(usage, "input_tokens_details"));
        SetInt(span, ReasoningTokens, Get(usage, "output_tokens_details", "reasoning_tokens"));
        FinishReasons(span, [Get(response, "status")]);
        var texts = new List<string>();
        var calls = new List<Dictionary<string, object?>>();
        foreach (var item in Items(Get(response, "output")))
        {
            switch (Str(Get(item, "type")))
            {
                case "message":
                    texts.AddRange(Items(Get(item, "content"))
                        .Where(part => Str(Get(part, "type")) == "output_text")
                        .Select(part => Str(Get(part, "text")) ?? ""));
                    break;
                case "function_call":
                    calls.Add(ToolCall(Get(item, "call_id"), Get(item, "name"), Get(item, "arguments")));
                    break;
            }
        }

        span.SetOutput(Message(Joined(texts), calls));
    }

    public override IStreamAccumulator Stream() => new Accumulator();

    private sealed class Accumulator : IStreamAccumulator
    {
        private readonly List<string> _text = [];
        private JsonNode? _final;

        public bool Done => _final is not null;

        public void Add(JsonNode chunk)
        {
            switch (Str(Get(chunk, "type")))
            {
                case "response.output_text.delta":
                    _text.Add(Str(Get(chunk, "delta")) ?? "");
                    break;
                case "response.completed" or "response.incomplete" or "response.failed":
                    _final = Get(chunk, "response");
                    break;
            }
        }

        public void Finish(PulseSpan span)
        {
            if (_final is not null)
            {
                Instance.Response(span, _final);
            }
            else if (_text.Count > 0)
            {
                span.SetOutput(Message(Joined(_text), []));
            }
        }
    }
}

/// <summary><c>POST …/embeddings</c>.</summary>
internal sealed class OpenAiEmbeddings : Operation
{
    public static readonly OpenAiEmbeddings Instance = new();

    public override string Name => "embeddings";

    public override string Family => "openai";

    public override void Request(PulseSpan span, JsonObject body, Uri uri)
    {
        Model(span, body["model"]);
        span.SetInput(body["input"]);
    }

    public override void Response(PulseSpan span, JsonNode response)
    {
        Model(span, Get(response, "model"));
        span.SetUsage(Int(Get(response, "usage", "prompt_tokens")), null);
        var data = Items(Get(response, "data")).ToList();
        span.SetAttribute("pulse.embeddings.count", data.Count);
        // With encoding_format "base64" the vector is a string, and its length says nothing.
        if (data.Count > 0 && Get(data[0], "embedding") is JsonArray { Count: > 0 } embedding)
        {
            span.SetAttribute("pulse.embeddings.dimensions", embedding.Count);
        }
    }
}
