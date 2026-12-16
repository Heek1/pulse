using System.Text;
using System.Text.Json.Nodes;
using static Pulse.Llm.Fields;

namespace Pulse.Llm;

/// <summary><c>POST …/v1/messages</c>: Anthropic's Messages API.</summary>
internal sealed class AnthropicMessages : Operation
{
    public static readonly AnthropicMessages Instance = new();

    private static readonly KeyValuePair<string, string>[] Parameters =
    [
        new("temperature", "gen_ai.request.temperature"),
        new("top_p", "gen_ai.request.top_p"),
        new("top_k", "gen_ai.request.top_k"),
        new("max_tokens", "gen_ai.request.max_tokens"),
    ];

    public override string Name => "chat";

    public override string Family => "anthropic";

    public override void Request(PulseSpan span, JsonObject body, Uri uri)
    {
        Model(span, body["model"]);
        Input(span, ("system", body["system"]), ("messages", body["messages"]));
        Fields.Parameters(span, body, Parameters);
    }

    public override void Response(PulseSpan span, JsonNode response)
    {
        Model(span, Get(response, "model"));
        Set(span, "gen_ai.response.id", Get(response, "id"));
        Usage(span, Get(response, "usage"));
        FinishReasons(span, [Get(response, "stop_reason")]);
        var texts = new List<string>();
        var calls = new List<Dictionary<string, object?>>();
        foreach (var block in Items(Get(response, "content")))
        {
            switch (Str(Get(block, "type")))
            {
                case "text":
                    texts.Add(Str(Get(block, "text")) ?? "");
                    break;
                case "tool_use":
                    calls.Add(ToolCall(Get(block, "id"), Get(block, "name"), Get(block, "input")));
                    break;
            }
        }

        span.SetOutput(Message(Joined(texts), calls));
    }

    public override IStreamAccumulator Stream() => new Accumulator();

    private static void Usage(PulseSpan span, JsonNode? usage, bool outputOnly = false)
    {
        if (!outputOnly)
        {
            var uncached = Int(Get(usage, "input_tokens"));
            var read = Get(usage, "cache_read_input_tokens");
            var written = Get(usage, "cache_creation_input_tokens");
            // Anthropic's input_tokens leaves out what was read from or written to the cache;
            // the span counts the whole prompt, as OpenAI does.
            span.InputTokens = uncached is null ? null : uncached + (Int(read) ?? 0) + (Int(written) ?? 0);
            Cache(span, read, written, Get(usage, "cache_creation", "ephemeral_1h_input_tokens"));
        }

        span.OutputTokens = Int(Get(usage, "output_tokens"));
    }

    private sealed class Accumulator : IStreamAccumulator
    {
        private readonly SortedDictionary<long, Block> _blocks = [];
        private JsonNode? _message;
        private JsonNode? _usage;
        private JsonNode? _stopReason;

        public bool Done { get; private set; }

        public void Add(JsonNode chunk)
        {
            switch (Str(Get(chunk, "type")))
            {
                case "message_start":
                    _message = Get(chunk, "message");
                    break;
                case "content_block_start":
                    var started = Get(chunk, "content_block");
                    var block = new Block(Str(Get(started, "type")), Get(started, "id"), Get(started, "name"));
                    block.Parts.Append(Str(Get(started, "text")));
                    _blocks[Int(Get(chunk, "index")) ?? 0] = block;
                    break;
                case "content_block_delta":
                    var index = Int(Get(chunk, "index")) ?? 0;
                    if (!_blocks.TryGetValue(index, out var open))
                    {
                        open = new Block("text", null, null);
                        _blocks[index] = open;
                    }

                    var delta = Get(chunk, "delta");
                    open.Parts.Append(Str(Get(delta, "text")) ?? Str(Get(delta, "partial_json")));
                    break;
                case "message_stop":
                    Done = true;
                    break;
                case "message_delta":
                    _usage = Get(chunk, "usage");
                    _stopReason = Str(Get(chunk, "delta", "stop_reason")) is null ? _stopReason : Get(chunk, "delta", "stop_reason");
                    break;
            }
        }

        public void Finish(PulseSpan span)
        {
            if (_message is not null)
            {
                Model(span, Get(_message, "model"));
                Set(span, "gen_ai.response.id", Get(_message, "id"));
                Usage(span, Get(_message, "usage"));
            }

            if (_usage is not null)
            {
                Usage(span, _usage, outputOnly: true); // the cumulative output count
            }

            FinishReasons(span, [_stopReason]);
            var texts = new List<string>();
            var calls = new List<Dictionary<string, object?>>();
            foreach (var block in _blocks.Values)
            {
                if (block.Type == "text")
                {
                    texts.Add(block.Parts.ToString());
                }
                else if (block.Type == "tool_use")
                {
                    calls.Add(ToolCall(block.Id, block.Name, ParseArguments(block.Parts.ToString())));
                }
            }

            span.SetOutput(Message(Joined(texts), calls));
        }

        private sealed record Block(string? Type, JsonNode? Id, JsonNode? Name)
        {
            public StringBuilder Parts { get; } = new();
        }
    }
}
