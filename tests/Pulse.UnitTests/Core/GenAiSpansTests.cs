using System.Text.Json;
using System.Text.Json.Nodes;
using Pulse.Core.Ingest;
using Pulse.Core.Metrics;
using Pulse.Core.Otlp;
using Pulse.Core.Pricing;
using Pulse.Core.Query;

namespace Pulse.UnitTests.Core;

public sealed class GenAiSpansTests
{
    private const string TraceId = "4bf92f3577b34da6a3ce929d0e0e4736";
    private const string RootId = "00f067aa0ba902b7";
    private const string ChildId = "00f067aa0ba902b8";
    private const ulong Start = 1_796_212_800_000_000_000; // 2026-12-02T12:00:00Z
    private static readonly DateTimeOffset Received = new(2026, 12, 2, 12, 0, 5, TimeSpan.Zero);

    [Fact]
    public void ChatSpan_UsesTheCurrentConventions()
    {
        var request = Map(Span(ChildId, RootId,
            ("gen_ai.operation.name", "chat"),
            ("gen_ai.provider.name", "anthropic"),
            ("gen_ai.request.model", "claude-opus-5-5"),
            ("gen_ai.response.model", "claude-opus-5-5-20261101"),
            ("gen_ai.usage.input_tokens", 1200L),
            ("gen_ai.usage.output_tokens", "340"),
            ("gen_ai.system_instructions", """[{"type":"text","content":"Be brief."}]"""),
            ("gen_ai.input.messages", """[{"role":"user","parts":[{"type":"text","content":"Hi"}]}]"""),
            ("gen_ai.output.messages", """[{"role":"assistant","parts":[{"type":"text","content":"Hello"}]}]"""),
            ("http.status_code", 200L)));

        request.Kind.ShouldBe("llm");
        request.Name.ShouldBe("chat");
        request.Provider.ShouldBe("anthropic");
        request.Model.ShouldBe("claude-opus-5-5-20261101");
        request.InputTokens.ShouldBe(1200);
        request.OutputTokens.ShouldBe(340);
        request.Status.ShouldBe("ok");
        request.StartedAt.ShouldBe(new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero));
        request.EndedAt.ShouldBe(new DateTimeOffset(2026, 12, 2, 12, 0, 1, TimeSpan.Zero));
        request.Input!.Value.GetRawText().ShouldBe(
            """{"system_instructions":[{"type":"text","content":"Be brief."}],"messages":[{"role":"user","parts":[{"type":"text","content":"Hi"}]}]}""");
        request.Output!.Value.GetRawText().ShouldBe("""[{"role":"assistant","parts":[{"type":"text","content":"Hello"}]}]""");
        Keys(request.Attributes).ShouldBe(["service.name", "gen_ai.operation.name", "gen_ai.provider.name", "gen_ai.request.model", "gen_ai.response.model", "gen_ai.usage.input_tokens", "gen_ai.usage.output_tokens", "http.status_code"]);
        request.Trace.ShouldBeNull();
    }

    [Fact]
    public void OlderConventions_AreRead()
    {
        var request = Map(Span(ChildId, RootId,
            ("gen_ai.system", "OpenAI"),
            ("gen_ai.request.model", "gpt-4.1-mini"),
            ("gen_ai.usage.prompt_tokens", 900L),
            ("gen_ai.usage.completion_tokens", 120L),
            ("gen_ai.prompt.0.role", "system"),
            ("gen_ai.prompt.0.content", "Be brief."),
            ("gen_ai.prompt.1.role", "user"),
            ("gen_ai.prompt.1.content", "Hi"),
            ("gen_ai.completion.0.role", "assistant"),
            ("gen_ai.completion.0.content", "Hello")));

        request.Kind.ShouldBe("llm");
        request.Provider.ShouldBe("openai");
        request.Model.ShouldBe("gpt-4.1-mini");
        request.InputTokens.ShouldBe(900);
        request.OutputTokens.ShouldBe(120);
        request.Input!.Value.GetRawText().ShouldBe("""[{"role":"system","content":"Be brief."},{"role":"user","content":"Hi"}]""");
        request.Output!.Value.GetRawText().ShouldBe("""[{"role":"assistant","content":"Hello"}]""");
        Keys(request.Attributes).ShouldNotContain(key => key.StartsWith("gen_ai.prompt", StringComparison.Ordinal));
    }

    [Fact]
    public void PromptNameAndVersion_AreKept_NextToIndexedMessages()
    {
        var request = Map(Span(ChildId, RootId,
            ("gen_ai.request.model", "gpt-4.1-mini"),
            ("gen_ai.prompt.name", "answer_ticket"),
            ("gen_ai.prompt.version", 4L),
            ("gen_ai.prompt.0.role", "user"),
            ("gen_ai.prompt.0.content", "Hi")));

        request.Input!.Value.GetRawText().ShouldBe("""[{"role":"user","content":"Hi"}]""");
        Keys(request.Attributes).ShouldContain("gen_ai.prompt.name");
        Keys(request.Attributes).ShouldContain("gen_ai.prompt.version");
        Keys(request.Attributes).ShouldNotContain("gen_ai.prompt.0.content");
    }

    /// <summary>What <c>generateText</c> of the Vercel AI SDK 5 and 6 sends for its model call.</summary>
    [Fact]
    public void AiSdkCall_IsReadLikeAnyOther()
    {
        var request = Map(Span(ChildId, RootId,
            ("ai.operationId", "ai.streamText.doStream"),
            ("ai.model.provider", "openai.responses"),
            ("ai.model.id", "gpt-4.1"),
            ("gen_ai.system", "openai.responses"),
            ("gen_ai.request.model", "gpt-4.1"),
            ("gen_ai.usage.input_tokens", 1200L),
            ("ai.usage.outputTokens", 34L),
            ("ai.usage.cachedInputTokens", 1000L),
            ("ai.request.headers.authorization", "Bearer not-for-pulse"),
            ("ai.response.msToFirstChunk", 180L),
            ("ai.prompt.messages", """[{"role":"user","content":[{"type":"text","text":"Where is order 7?"}]}]"""),
            ("ai.response.text", "Let me look."),
            ("ai.response.toolCalls", """[{"toolCallId":"c1","toolName":"get_order","input":{"id":7}}]""")));

        request.Kind.ShouldBe("llm");
        request.Provider.ShouldBe("openai");
        request.Model.ShouldBe("gpt-4.1");
        request.InputTokens.ShouldBe(1200);
        request.OutputTokens.ShouldBe(34);
        request.Input!.Value.GetRawText().ShouldBe("""[{"role":"user","content":[{"type":"text","text":"Where is order 7?"}]}]""");
        request.Output!.Value.GetRawText().ShouldBe(
            """{"role":"assistant","content":"Let me look.","tool_calls":[{"id":"c1","name":"get_order","arguments":{"id":7}}]}""");
        CacheUsage.From(request.Attributes, 1200).Read.ShouldBe(1000);
        FirstToken.From(request.Attributes, 1000).ShouldBe(180);
        Keys(request.Attributes).ShouldNotContain(key => key.StartsWith("ai.request.headers", StringComparison.Ordinal) || key.StartsWith("ai.prompt", StringComparison.Ordinal));
    }

    [Fact]
    public void AiSdkOperation_IsAnAgent_NamedByItsFunction()
    {
        var request = Map(Span(RootId, null,
            ("ai.operationId", "ai.generateText"),
            ("ai.model.provider", "openai.responses"),
            ("ai.model.id", "gpt-4.1"),
            ("ai.telemetry.functionId", "answer_ticket"),
            ("ai.telemetry.metadata.userId", "user-7"),
            ("ai.telemetry.metadata.sessionId", "chat-1"),
            ("ai.usage.inputTokens", 1200L),
            ("ai.prompt", """{"prompt":"Where is order 7?"}"""),
            ("ai.response.text", "It ships tomorrow.")));

        request.Kind.ShouldBe("agent");
        request.InputTokens.ShouldBeNull();
        request.Trace!.Name.ShouldBe("answer_ticket");
        request.Trace.UserRef.ShouldBe("user-7");
        request.Trace.SessionRef.ShouldBe("chat-1");
        TurnText.Asked(request.Input).ShouldBe("Where is order 7?");
        TurnText.Answered(request.Output).ShouldBe("It ships tomorrow.");
    }

    [Fact]
    public void AiSdkToolsAndEmbeddings_KeepWhatTheyDid_NotTheVectors()
    {
        var tool = Map(Span(ChildId, RootId,
            ("ai.operationId", "ai.toolCall"),
            ("ai.toolCall.name", "get_order"),
            ("ai.toolCall.args", """{"id":7}"""),
            ("ai.toolCall.result", """{"state":"shipped"}""")));
        tool.Kind.ShouldBe("tool");
        tool.Input!.Value.GetRawText().ShouldBe("""{"id":7}""");
        tool.Output!.Value.GetRawText().ShouldBe("""{"state":"shipped"}""");

        var embedding = Map(Span(ChildId, RootId,
            ("ai.operationId", "ai.embed.doEmbed"),
            ("ai.model.provider", "openai.embedding"),
            ("ai.model.id", "text-embedding-3-small"),
            ("ai.usage.tokens", 12L),
            ("ai.values", "where is my order"),
            ("ai.embeddings", "[0.1,0.2]")));
        embedding.Kind.ShouldBe("llm");
        embedding.Provider.ShouldBe("openai");
        embedding.InputTokens.ShouldBe(12);
        embedding.Input!.Value.GetString().ShouldBe("where is my order");
        embedding.Output.ShouldBeNull();
        Keys(embedding.Attributes).ShouldNotContain("ai.embeddings");
    }

    /// <summary>The Vercel AI SDK 7 names every root span after its model; the function says which one it was.</summary>
    [Fact]
    public void NamedAgent_NamesItsTrace()
    {
        var root = Span(RootId, null, ("gen_ai.operation.name", "invoke_agent"), ("gen_ai.agent.name", "answer_ticket")) with { Name = "invoke_agent gpt-4.1" };

        var request = Map(root);

        request.Name.ShouldBe("invoke_agent gpt-4.1");
        request.Trace!.Name.ShouldBe("answer_ticket");
    }

    [Fact]
    public void MessageEvents_BecomeInputAndOutput()
    {
        var span = Span(ChildId, RootId, ("gen_ai.operation.name", "chat")) with
        {
            Events =
            [
                new OtlpEvent("gen_ai.system.message", Start, [Attribute("content", "Be brief.")]),
                new OtlpEvent("gen_ai.user.message", Start, [Attribute("content", "Hi")]),
                new OtlpEvent("gen_ai.choice", Start, [Attribute("index", 0L), Attribute("finish_reason", "stop")]),
            ],
        };

        var request = Map(span);

        request.Input!.Value.GetRawText().ShouldBe("""[{"content":"Be brief.","role":"system"},{"content":"Hi","role":"user"}]""");
        request.Output!.Value.GetRawText().ShouldBe("""[{"index":0,"finish_reason":"stop"}]""");
    }

    [Theory]
    [InlineData("gcp.vertex_ai", "models/gemini-2.5-pro", "google", "gemini-2.5-pro")]
    [InlineData("azure.ai.openai", "gpt-4.1", "openai", "gpt-4.1")]
    [InlineData("mistral_ai", "mistral-large", "mistral", "mistral-large")]
    [InlineData("gateway", "openai/gpt-5", "openai", "gpt-5")]
    [InlineData("openrouter", "anthropic/claude-sonnet-5", "anthropic", "claude-sonnet-5")]
    [InlineData("openrouter", "mistralai/mistral-large", "mistral", "mistral-large")]
    [InlineData("gateway", "gpt-5", "gateway", "gpt-5")]
    [InlineData("huggingface", "meta-llama/Llama-4", "huggingface", "meta-llama/Llama-4")]
    [InlineData("not a token", "has space", null, null)]
    public void ProvidersAndModels_AreNormalised(string provider, string model, string? expectedProvider, string? expectedModel)
    {
        var request = Map(Span(ChildId, RootId, ("gen_ai.provider.name", provider), ("gen_ai.request.model", model)));

        request.Provider.ShouldBe(expectedProvider);
        request.Model.ShouldBe(expectedModel);
    }

    [Fact]
    public void AGatewaysResponse_CanNameTheModelAlone()
    {
        var request = Map(Span(
            ChildId,
            RootId,
            ("gen_ai.provider.name", "gateway"),
            ("gen_ai.request.model", "openai/gpt-5"),
            ("gen_ai.response.model", "gpt-5-2026-08-07")));

        request.Provider.ShouldBe("openai");
        request.Model.ShouldBe("gpt-5-2026-08-07");
    }

    [Theory]
    [InlineData("execute_tool", "tool")]
    [InlineData("invoke_agent", "agent")]
    [InlineData("create_agent", "agent")]
    [InlineData("embeddings", "llm")]
    [InlineData("text_completion", "llm")]
    public void Operation_PicksTheKind(string operation, string kind) =>
        Map(Span(ChildId, RootId, ("gen_ai.operation.name", operation))).Kind.ShouldBe(kind);

    /// <summary>An agent's span carries the sum of its calls; counting it too would double the trace.</summary>
    [Fact]
    public void AgentSpan_KeepsItsUsageAsAttributes_NotAsTokens()
    {
        var request = Map(Span(ChildId, RootId,
            ("gen_ai.operation.name", "invoke_agent"),
            ("gen_ai.provider.name", "openai"),
            ("gen_ai.request.model", "gpt-4.1"),
            ("gen_ai.usage.input_tokens", 1200L),
            ("gen_ai.usage.output_tokens", 340L)));

        request.Kind.ShouldBe("agent");
        request.InputTokens.ShouldBeNull();
        request.OutputTokens.ShouldBeNull();
        Keys(request.Attributes).ShouldContain("gen_ai.usage.input_tokens");
    }

    [Fact]
    public void Kind_FallsBackOnOtherHints()
    {
        Map(Span(ChildId, RootId, ("db.system.name", "postgresql"))).Kind.ShouldBe("retrieval");
        Map(Span(ChildId, RootId, ("http.route", "/answer"))).Kind.ShouldBe("chain");
    }

    [Fact]
    public void ToolSpan_KeepsArgumentsAndResult()
    {
        var request = Map(Span(ChildId, RootId,
            ("gen_ai.operation.name", "execute_tool"),
            ("gen_ai.tool.name", "get_order"),
            ("gen_ai.tool.call.arguments", """{"id":42}"""),
            ("gen_ai.tool.call.result", "shipped")));

        request.Input!.Value.GetRawText().ShouldBe("""{"id":42}""");
        request.Output!.Value.GetString().ShouldBe("shipped");
        Keys(request.Attributes).ShouldBe(["service.name", "gen_ai.operation.name", "gen_ai.tool.name"]);
    }

    [Fact]
    public void FailedSpan_TakesItsMessageFromTheStatus_ThenTheException_ThenTheErrorType()
    {
        var failed = Span(ChildId, RootId, ("error.type", "timeout")) with { StatusCode = OtlpTraces.StatusError };
        var exception = new OtlpEvent("exception", Start, [Attribute("exception.message", "socket closed")]);

        Map(failed with { StatusMessage = "rate limited" }).ErrorMessage.ShouldBe("rate limited");
        Map(failed with { Events = [exception] }).ErrorMessage.ShouldBe("socket closed");
        var request = Map(failed);
        request.Status.ShouldBe("error");
        request.ErrorMessage.ShouldBe("timeout");
        Map(failed with { StatusCode = 1 }).Status.ShouldBe("ok");
    }

    [Fact]
    public void RootSpan_DescribesTheTrace()
    {
        var root = Span(RootId, null,
            ("user.id", "user-7"),
            ("gen_ai.conversation.id", "conv-1"),
            (GenAiSpans.TagsAttribute, "beta, eu ,beta,")) with
        { Name = "answer_ticket" };

        var trace = Map(root).Trace.ShouldNotBeNull();

        trace.Name.ShouldBe("answer_ticket");
        trace.UserRef.ShouldBe("user-7");
        trace.SessionRef.ShouldBe("conv-1");
        trace.Tags.ShouldBe(["beta", "eu"]);
        trace.Metadata!.Value.GetRawText().ShouldBe("""{"service.name":"support-bot","service.version":"1.4.0","deployment.environment.name":"production"}""");
    }

    [Fact]
    public void ChildSpan_AddsWhoButDoesNotNameTheTrace()
    {
        var child = Span(ChildId, RootId, ("enduser.id", "user-9")) with
        {
            Attributes = [Attribute("enduser.id", "user-9"), new OtlpKeyValue(GenAiSpans.TagsAttribute, new JsonArray("vip", 3, "vip"))],
        };

        var trace = Map(child).Trace.ShouldNotBeNull();

        trace.Name.ShouldBeNull();
        trace.UserRef.ShouldBe("user-9");
        trace.Tags.ShouldBe(["vip"]);
        trace.Metadata.ShouldBeNull();
    }

    [Fact]
    public void Names_AreCleanedAndCut()
    {
        Map(Span(ChildId, RootId) with { Name = "  chat\nnow  " }).Name.ShouldBe("chat now");
        Map(Span(ChildId, RootId) with { Name = new string('x', 300) }).Name!.Length.ShouldBe(IngestLimits.MaxNameLength);
        Map(Span(ChildId, RootId, ("gen_ai.operation.name", "chat")) with { Name = "" }).Name.ShouldBe("chat");
    }

    [Fact]
    public void CacheCounts_StayInTheAttributes_WherePricingReadsThem()
    {
        var request = Map(Span(ChildId, RootId,
            ("gen_ai.operation.name", "chat"),
            ("gen_ai.provider.name", "anthropic"),
            ("gen_ai.request.model", "claude-opus-5-5"),
            ("gen_ai.usage.input_tokens", 10_000L),
            ("gen_ai.usage.cache_read.input_tokens", 8_000L),
            ("gen_ai.usage.cache_creation.input_tokens", 1_500L)));

        CacheUsage.From(request.Attributes, (int?)request.InputTokens).ShouldBe(new CacheUsage(8_000, 1_500, 0));
    }

    [Fact]
    public void Attributes_StayWithinTheIngestLimits()
    {
        var many = Enumerable.Range(0, 100).Select(i => Attribute($"k{i}", new string('v', 400))).ToList();

        var attributes = Map(Span(ChildId, RootId) with { Attributes = many }).Attributes!.Value;

        attributes.EnumerateObject().Count().ShouldBeLessThanOrEqualTo(IngestLimits.MaxAttributes);
        System.Text.Encoding.UTF8.GetByteCount(attributes.GetRawText()).ShouldBeLessThanOrEqualTo(IngestLimits.MaxAttributesBytes);
    }

    [Fact]
    public void MappedSpans_PassTheValidator()
    {
        var spans = new[]
        {
            Span(RootId, null, ("user.id", "user-7")) with { Name = "answer_ticket" },
            Span(ChildId, RootId, ("gen_ai.operation.name", "chat"), ("gen_ai.provider.name", "openai"), ("gen_ai.request.model", "gpt-4.1"),
                ("gen_ai.input.messages", new string('x', 40_000))),
        };

        var result = SpanBatchValidator.ValidateEach([.. spans.Select(GenAiSpans.ToRequest)], Received);

        result.Rejected.ShouldBe(0);
        result.FirstProblem.ShouldBeNull();
        result.Spans.Count.ShouldBe(2);
        result.Spans[1].Kind.ShouldBe(SpanKind.Llm);
        result.Spans[1].Input!.Value.GetProperty(SpanBatchValidator.TruncatedMarker).GetBoolean().ShouldBeTrue();
        result.Spans[0].Trace!.UserRef.ShouldBe("user-7");
    }

    [Fact]
    public void ValidateEach_LeavesOutBadAndRepeatedSpans_AndSaysWhy()
    {
        var good = GenAiSpans.ToRequest(Span(RootId, null));
        var old = good with { SpanId = ChildId, StartedAt = Received.AddDays(-8) };
        var missingTimes = good with { SpanId = "00f067aa0ba902b9", StartedAt = null, EndedAt = null };

        var result = SpanBatchValidator.ValidateEach([good, old, good, missingTimes], Received);

        result.Spans.ShouldHaveSingleItem().SpanId.ShouldBe(Convert.ToInt64(RootId, 16));
        result.Rejected.ShouldBe(3);
        result.FirstProblem.ShouldBe($"span {ChildId}.startedAt must be within the last 7 days.");
    }

    private static SpanRequest Map(OtlpSpan span) => GenAiSpans.ToRequest(span);

    private static OtlpSpan Span(string spanId, string? parentSpanId, params (string Key, object Value)[] attributes) => new(
        TraceId,
        spanId,
        parentSpanId,
        string.Empty,
        Kind: 3,
        Start,
        Start + 1_000_000_000,
        [.. attributes.Select(a => Attribute(a.Key, a.Value))],
        [],
        StatusCode: 0,
        StatusMessage: null,
        [
            Attribute("service.name", "support-bot"),
            Attribute("service.version", "1.4.0"),
            Attribute("deployment.environment.name", "production"),
            Attribute("host.name", "web-1"),
        ]);

    private static OtlpKeyValue Attribute(string key, object value) => new(key, value switch
    {
        string text => JsonValue.Create(text),
        long number => JsonValue.Create(number),
        _ => throw new ArgumentOutOfRangeException(nameof(value)),
    });

    private static List<string> Keys(JsonElement? attributes) =>
        attributes is { } element ? [.. element.EnumerateObject().Select(p => p.Name)] : [];
}
