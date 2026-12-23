using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Time.Testing;

namespace Pulse.Llm.Tests;

[Collection(nameof(SdkState))]
public sealed class HandlerTests : IDisposable
{
    private const string OpenAiChatUrl = "https://api.openai.com/v1/chat/completions";
    private const string Messages = """[{"role":"user","content":"Capital of France?"}]""";

    private static readonly string[] GeminiChunks =
    [
        """{"responseId":"resp-2","modelVersion":"gemini-2.5-pro-002","candidates":[{"content":{"role":"model","parts":[{"text":"Checking "}]}}]}""",
        """{"candidates":[{"content":{"role":"model","parts":[{"text":"the weather."}]}}],"usageMetadata":{"promptTokenCount":8,"candidatesTokenCount":3}}""",
        """{"candidates":[{"finishReason":"STOP","content":{"role":"model","parts":[{"functionCall":{"id":"call-1","name":"weather","args":{"city":"Paris"}}}]}}],"usageMetadata":{"promptTokenCount":8,"candidatesTokenCount":9}}""",
    ];

    private readonly FakePulse _pulse = new();
    private readonly FakeProvider _provider = new();
    private readonly ListLogger _logger = new();
    private readonly HttpClient _client;

    public HandlerTests()
    {
        Log.Use(_logger);
        PulseSdk.Replace(TestClients.Create(_pulse));
        _client = new HttpClient(new PulseHandler(_provider));
    }

    public void Dispose()
    {
        _client.Dispose();
        PulseSdk.Replace(new PulseClient(Config.Disabled));
        Log.Use(null);
        _pulse.Dispose();
    }

    // -- OpenAI: chat completions ----------------------------------------------------------------

    [Fact]
    public async Task A_chat_completion_is_recorded_and_both_bodies_pass_unchanged()
    {
        const string request = $$"""{"model":"gpt-5","messages":{{Messages}},"temperature":0.2,"max_completion_tokens":50}""";
        const string reply = """
            {"id":"chatcmpl-1","object":"chat.completion","model":"gpt-5-2026-08-07",
             "choices":[{"index":0,"message":{"role":"assistant","content":"Paris."},"finish_reason":"stop"}],
             "usage":{"prompt_tokens":20,"completion_tokens":2,"prompt_tokens_details":{"cached_tokens":8},"completion_tokens_details":{"reasoning_tokens":0}}}
            """;
        _provider.Respond = _ => FakeProvider.Json(reply);

        using var response = await _client.PostAsync(OpenAiChatUrl, Body(request), Token);

        (await response.Content.ReadAsStringAsync(Token)).ShouldBe(reply);
        _provider.Requests.Single().Body.ShouldBe(request);
        var span = await SentSpan();
        span["kind"]!.GetValue<string>().ShouldBe("llm");
        span["name"]!.GetValue<string>().ShouldBe("chat gpt-5");
        span["provider"]!.GetValue<string>().ShouldBe("openai");
        span["model"]!.GetValue<string>().ShouldBe("gpt-5-2026-08-07");
        span["inputTokens"]!.GetValue<long>().ShouldBe(20);
        span["outputTokens"]!.GetValue<long>().ShouldBe(2);
        span["status"]!.GetValue<string>().ShouldBe("ok");
        span["input"]!.ToJsonString().ShouldBe($$"""{"messages":{{Messages}}}""");
        span["output"]!.ToJsonString().ShouldBe("""{"role":"assistant","content":"Paris."}""");
        span["attributes"]!.ToJsonString().ShouldBe(
            """{"gen_ai.request.temperature":0.2,"gen_ai.request.max_tokens":50,"gen_ai.response.id":"chatcmpl-1","gen_ai.usage.cache_read.input_tokens":8,"pulse.usage.reasoning_tokens":0,"gen_ai.response.finish_reasons":"stop"}""");
    }

    [Fact]
    public async Task Tool_calls_and_refusals_are_recorded_and_several_choices_become_a_list()
    {
        _provider.Respond = _ => FakeProvider.Json("""
            {"model":"gpt-5","choices":[
              {"index":0,"finish_reason":"tool_calls","message":{"role":"assistant","content":null,
                "tool_calls":[{"id":"call_1","type":"function","function":{"name":"weather","arguments":"{}"}}]}},
              {"index":1,"finish_reason":"stop","message":{"role":"assistant","content":null,"refusal":"I can't help with that."}}]}
            """);

        using var response = await _client.PostAsync(OpenAiChatUrl, Body($$"""{"model":"gpt-5","messages":{{Messages}},"n":2}"""), Token);

        var span = await SentSpan();
        span["output"]!.ToJsonString(Wire.Compact).ShouldBe(
            """[{"role":"assistant","content":null,"tool_calls":[{"id":"call_1","name":"weather","arguments":"{}"}]},{"role":"assistant","content":"I can't help with that."}]""");
        Attribute(span, "gen_ai.response.finish_reasons")!.GetValue<string>().ShouldBe("tool_calls,stop");
    }

    [Fact]
    public async Task An_error_response_marks_the_span_failed_and_reaches_the_caller_unchanged()
    {
        const string error = """{"error":{"message":"Rate limit reached for gpt-5","type":"requests"}}""";
        _provider.Respond = _ => FakeProvider.Json(error, HttpStatusCode.TooManyRequests);

        using var response = await _client.PostAsync(OpenAiChatUrl, Body($$"""{"model":"gpt-5","messages":{{Messages}}}"""), Token);

        response.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        (await response.Content.ReadAsStringAsync(Token)).ShouldBe(error);
        var span = await SentSpan();
        span["status"]!.GetValue<string>().ShouldBe("error");
        span["errorMessage"]!.GetValue<string>().ShouldBe("HTTP 429: Rate limit reached for gpt-5");
        span["model"]!.GetValue<string>().ShouldBe("gpt-5");
    }

    [Fact]
    public async Task A_failed_send_marks_the_span_failed_and_the_exception_reaches_the_caller()
    {
        var thrown = new HttpRequestException("the connection was reset");
        _provider.Respond = _ => throw thrown;

        var caught = await Should.ThrowAsync<HttpRequestException>(() => _client.PostAsync(OpenAiChatUrl, Body("""{"model":"gpt-5"}"""), Token));

        caught.ShouldBeSameAs(thrown);
        var span = await SentSpan();
        span["errorMessage"]!.GetValue<string>().ShouldBe("HttpRequestException: the connection was reset");
    }

    [Theory]
    [InlineData(OpenAiChatUrl, "Authorization", "Bearer provider-credential")]
    [InlineData("https://api.anthropic.com/v1/messages", "x-api-key", "provider-credential")]
    [InlineData("https://generativelanguage.googleapis.com/v1beta/models/gemini-2.5-flash:generateContent?key=provider-credential", null, null)]
    public async Task The_provider_key_is_sent_to_the_provider_but_never_recorded(string url, string? header, string? value)
    {
        _provider.Respond = _ => FakeProvider.Json("""{"error":{"message":"No access"}}""", HttpStatusCode.Forbidden);
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = Body("""{"model":"any"}""") };
        if (header is not null)
        {
            request.Headers.Add(header, value);
        }

        using var response = await _client.SendAsync(request, Token);

        var sent = _provider.Requests.Single().Request;
        $"{sent.RequestUri} {sent.Headers}".ShouldContain("provider-credential");
        (await SentSpan())["status"]!.GetValue<string>().ShouldBe("error");
        Encoding.UTF8.GetString(_pulse.Requests.Single().Json).ShouldNotContain("provider-credential");
    }

    [Fact]
    public async Task Personal_data_is_masked_in_the_span_but_sent_to_the_provider_as_written()
    {
        const string request = """{"model":"gpt-5","messages":[{"role":"user","content":"Reply to jane.doe@example.com"}]}""";

        using var response = await _client.PostAsync(OpenAiChatUrl, Body(request), Token);

        _provider.Requests.Single().Body.ShouldBe(request);
        var input = (await SentSpan())["input"]!.ToJsonString(Wire.Compact);
        input.ShouldContain("Reply to <email:");
        input.ShouldNotContain("jane.doe");
    }

    [Fact]
    public async Task A_stream_is_handed_through_byte_for_byte_and_recorded_chunk_by_chunk()
    {
        var events = FakeProvider.Sse(
            """{"id":"chatcmpl-2","model":"gpt-5-2026-08-07","choices":[{"index":0,"delta":{"role":"assistant","content":"Par"}}]}""",
            """{"id":"chatcmpl-2","model":"gpt-5-2026-08-07","choices":[{"index":0,"delta":{"content":"is."}}]}""",
            """{"id":"chatcmpl-2","choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"id":"call_1","function":{"name":"weather","arguments":"{\"city\":"}}]}}]}""",
            """{"id":"chatcmpl-2","choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"function":{"arguments":"\"Paris\"}"}}]},"finish_reason":"tool_calls"}]}""",
            """{"id":"chatcmpl-2","choices":[],"usage":{"prompt_tokens":9,"completion_tokens":5}}""",
            "[DONE]");
        var time = new FakeTimeProvider();
        PulseSdk.Replace(TestClients.Create(_pulse, time: time));
        _provider.Respond = _ =>
        {
            time.Advance(TimeSpan.FromMilliseconds(250));
            return FakeProvider.Events(events);
        };

        using var response = await Stream(OpenAiChatUrl, """{"model":"gpt-5","stream":true,"stream_options":{"include_usage":true}}""");
        var read = await ReadAll(response, bufferSize: 7); // events split across reads

        read.ShouldBe(events);
        var span = await SentSpan();
        span["name"]!.GetValue<string>().ShouldBe("chat gpt-5");
        span["model"]!.GetValue<string>().ShouldBe("gpt-5-2026-08-07");
        span["inputTokens"]!.GetValue<long>().ShouldBe(9);
        span["outputTokens"]!.GetValue<long>().ShouldBe(5);
        span["output"]!.ToJsonString(Wire.Compact).ShouldBe(
            """{"role":"assistant","content":"Paris.","tool_calls":[{"id":"call_1","name":"weather","arguments":"{\"city\":\"Paris\"}"}]}""");
        Attribute(span, "pulse.stream")!.GetValue<bool>().ShouldBeTrue();
        Attribute(span, "pulse.time_to_first_token_ms")!.GetValue<double>().ShouldBe(250);
        Attribute(span, "gen_ai.response.finish_reasons")!.GetValue<string>().ShouldBe("tool_calls");
        Attribute(span, "pulse.stream.incomplete").ShouldBeNull();
    }

    [Fact]
    public async Task A_stream_left_early_is_marked_incomplete()
    {
        var first = """{"choices":[{"index":0,"delta":{"content":"Par"}}]}""";
        _provider.Respond = _ => FakeProvider.Events(FakeProvider.Sse(first, """{"choices":[{"index":0,"delta":{"content":"is."}}]}""", "[DONE]"));

        using (var response = await Stream(OpenAiChatUrl, """{"model":"gpt-5","stream":true}"""))
        {
            await using var body = await response.Content.ReadAsStreamAsync(Token);
            await body.ReadExactlyAsync(new byte[FakeProvider.Sse(first).Length], Token); // the first event only
        }

        var span = await SentSpan();
        Attribute(span, "pulse.stream.incomplete")!.GetValue<bool>().ShouldBeTrue();
        span["output"]!.ToJsonString().ShouldBe("""{"role":"assistant","content":"Par"}""");
        span["status"]!.GetValue<string>().ShouldBe("ok");
    }

    [Fact]
    public async Task A_stream_left_after_the_provider_said_it_was_done_is_complete()
    {
        var events = FakeProvider.Sse("""{"choices":[{"index":0,"delta":{"content":"Hi"}}]}""", "[DONE]");
        _provider.Respond = _ => FakeProvider.Events(events);

        using (var response = await Stream(OpenAiChatUrl, """{"model":"gpt-5","stream":true}"""))
        {
            await using var body = await response.Content.ReadAsStreamAsync(Token);
            await body.ReadExactlyAsync(new byte[Encoding.UTF8.GetByteCount(events)], Token); // everything, but never the end of the stream
        }

        Attribute(await SentSpan(), "pulse.stream.incomplete").ShouldBeNull();
    }

    [Fact]
    public async Task A_stream_that_breaks_marks_the_span_failed_and_the_error_reaches_the_caller()
    {
        var events = Encoding.UTF8.GetBytes(FakeProvider.Sse("""{"choices":[{"index":0,"delta":{"content":"Par"}}]}"""));
        _provider.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new BreakingStream(events)) { Headers = { ContentType = new("text/event-stream") } },
        };

        using var response = await Stream(OpenAiChatUrl, """{"model":"gpt-5","stream":true}""");
        await Should.ThrowAsync<IOException>(() => ReadAll(response));

        var span = await SentSpan();
        span["errorMessage"]!.GetValue<string>().ShouldBe("IOException: the connection broke");
        span["output"]!.ToJsonString().ShouldBe("""{"role":"assistant","content":"Par"}""");
    }

    [Fact]
    public async Task Synchronous_sends_are_recorded_too()
    {
        const string request = """{"model":"gpt-5","messages":[]}""";
        _provider.Respond = _ => FakeProvider.Json("""{"model":"gpt-5","usage":{"prompt_tokens":3,"completion_tokens":1}}""");

        using (var message = new HttpRequestMessage(HttpMethod.Post, OpenAiChatUrl) { Content = Body(request) })
        using (var response = _client.Send(message, Token))
        {
            response.StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        _provider.Respond = _ => FakeProvider.Events(FakeProvider.Sse("""{"choices":[{"index":0,"delta":{"content":"Hi"}}]}""", "[DONE]"));
        using (var message = new HttpRequestMessage(HttpMethod.Post, OpenAiChatUrl) { Content = Body("""{"model":"gpt-5","stream":true}""") })
        using (var response = _client.Send(message, HttpCompletionOption.ResponseHeadersRead, Token))
        using (var reader = new StreamReader(response.Content.ReadAsStream(Token)))
        {
            reader.ReadToEnd().ShouldContain("[DONE]");
        }

        _provider.Requests[0].Body.ShouldBe(request);
        await PulseSdk.FlushAsync();
        var spans = _pulse.Spans;
        spans.Count.ShouldBe(2);
        spans[0]["inputTokens"]!.GetValue<long>().ShouldBe(3);
        spans[1]["output"]!.ToJsonString().ShouldBe("""{"role":"assistant","content":"Hi"}""");
    }

    // -- OpenAI: responses and embeddings --------------------------------------------------------

    [Fact]
    public async Task A_response_is_recorded()
    {
        _provider.Respond = _ => FakeProvider.Json("""
            {"id":"resp_1","model":"gpt-5","status":"completed",
             "output":[{"type":"reasoning","summary":[]},
                       {"type":"message","content":[{"type":"output_text","text":"Hello"}]},
                       {"type":"function_call","call_id":"call_1","name":"lookup","arguments":"{}"}],
             "usage":{"input_tokens":5,"output_tokens":7,"output_tokens_details":{"reasoning_tokens":3}}}
            """);

        using var response = await _client.PostAsync("https://api.openai.com/v1/responses", Body("""{"model":"gpt-5","instructions":"Be brief","input":"Hi"}"""), Token);

        var span = await SentSpan();
        span["name"]!.GetValue<string>().ShouldBe("chat gpt-5");
        span["inputTokens"]!.GetValue<long>().ShouldBe(5);
        span["outputTokens"]!.GetValue<long>().ShouldBe(7);
        span["input"]!.ToJsonString().ShouldBe("""{"instructions":"Be brief","input":"Hi"}""");
        span["output"]!.ToJsonString().ShouldBe("""{"role":"assistant","content":"Hello","tool_calls":[{"id":"call_1","name":"lookup","arguments":"{}"}]}""");
        Attribute(span, "gen_ai.response.finish_reasons")!.GetValue<string>().ShouldBe("completed");
        Attribute(span, "pulse.usage.reasoning_tokens")!.GetValue<long>().ShouldBe(3);
    }

    [Fact]
    public async Task What_the_prompt_cache_read_and_wrote_is_recorded_with_the_write_lifetime()
    {
        _provider.Respond = _ => FakeProvider.Json("""
            {"model":"gpt-5","status":"completed","output":[],
             "usage":{"input_tokens":15000,"output_tokens":5,
                      "input_tokens_details":{"cached_tokens":12000,"cache_write_tokens":3000,
                                              "cache_write_tokens_details":{"ttl_30m_tokens":1000,"ttl_12h_tokens":2000}}}}
            """);

        using var response = await _client.PostAsync("https://api.openai.com/v1/responses", Body("""{"model":"gpt-5","input":"Hi"}"""), Token);

        var span = await SentSpan();
        span["inputTokens"]!.GetValue<long>().ShouldBe(15000); // OpenAI's input count already holds the cached tokens
        Attribute(span, "gen_ai.usage.cache_read.input_tokens")!.GetValue<long>().ShouldBe(12000);
        Attribute(span, "gen_ai.usage.cache_creation.input_tokens")!.GetValue<long>().ShouldBe(3000);
        Attribute(span, "pulse.usage.cache_creation.long_input_tokens")!.GetValue<long>().ShouldBe(2000);
    }

    [Fact]
    public async Task A_streamed_response_is_recorded_from_its_final_event()
    {
        string[] events =
        [
            "response.output_text.delta", """{"type":"response.output_text.delta","delta":"Hel"}""",
            "response.output_text.delta", """{"type":"response.output_text.delta","delta":"lo"}""",
            "response.completed", """
                {"type":"response.completed","response":{"model":"gpt-5","status":"completed",
                 "output":[{"type":"message","content":[{"type":"output_text","text":"Hello"}]}],"usage":{"input_tokens":1,"output_tokens":2}}}
                """.ReplaceLineEndings(""),
        ];
        _provider.Respond = _ => FakeProvider.Events(string.Concat(events.Chunk(2).Select(pair => $"event: {pair[0]}\ndata: {pair[1]}\n\n")));

        using var response = await Stream("https://api.openai.com/v1/responses", """{"model":"gpt-5","input":"Hi","stream":true}""");
        await ReadAll(response);

        var span = await SentSpan();
        span["outputTokens"]!.GetValue<long>().ShouldBe(2);
        span["output"]!.ToJsonString().ShouldBe("""{"role":"assistant","content":"Hello"}""");
    }

    [Fact]
    public async Task Embeddings_are_recorded()
    {
        _provider.Respond = _ => FakeProvider.Json("""
            {"model":"text-embedding-3-small","data":[{"embedding":[0.1,0.2,0.3]},{"embedding":[0.4,0.5,0.6]}],"usage":{"prompt_tokens":6}}
            """);

        using var response = await _client.PostAsync("https://api.openai.com/v1/embeddings", Body("""{"model":"text-embedding-3-small","input":["a","b"]}"""), Token);

        var span = await SentSpan();
        span["name"]!.GetValue<string>().ShouldBe("embeddings text-embedding-3-small");
        span["inputTokens"]!.GetValue<long>().ShouldBe(6);
        span.ContainsKey("outputTokens").ShouldBeFalse();
        span["input"]!.ToJsonString().ShouldBe("""["a","b"]""");
        Attribute(span, "pulse.embeddings.count")!.GetValue<long>().ShouldBe(2);
        Attribute(span, "pulse.embeddings.dimensions")!.GetValue<long>().ShouldBe(3);
    }

    // -- Anthropic -------------------------------------------------------------------------------

    [Fact]
    public async Task An_anthropic_message_is_recorded_with_cache_reads_counted_as_input()
    {
        _provider.Respond = _ => FakeProvider.Json("""
            {"id":"msg_1","model":"claude-opus-5-5","stop_reason":"end_turn",
             "content":[{"type":"thinking","thinking":"..."},{"type":"text","text":"Paris."}],
             "usage":{"input_tokens":30,"output_tokens":4,"cache_read_input_tokens":20,"cache_creation_input_tokens":0}}
            """);

        using var response = await _client.PostAsync(
            "https://api.anthropic.com/v1/messages",
            Body($$"""{"model":"claude-opus-5-5","system":"Be brief","messages":{{Messages}},"max_tokens":100}"""), Token);

        var span = await SentSpan();
        span["name"]!.GetValue<string>().ShouldBe("chat claude-opus-5-5");
        span["provider"]!.GetValue<string>().ShouldBe("anthropic");
        span["inputTokens"]!.GetValue<long>().ShouldBe(50); // 30 uncached + 20 read from the cache
        span["outputTokens"]!.GetValue<long>().ShouldBe(4);
        span["input"]!.ToJsonString().ShouldBe($$"""{"system":"Be brief","messages":{{Messages}}}""");
        span["output"]!.ToJsonString().ShouldBe("""{"role":"assistant","content":"Paris."}""");
        span["attributes"]!.ToJsonString().ShouldBe(
            """{"gen_ai.request.max_tokens":100,"gen_ai.response.id":"msg_1","gen_ai.usage.cache_read.input_tokens":20,"gen_ai.usage.cache_creation.input_tokens":0,"gen_ai.response.finish_reasons":"end_turn"}""");
    }

    [Fact]
    public async Task Anthropic_cache_writes_count_as_input_with_their_lifetime()
    {
        _provider.Respond = _ => FakeProvider.Json("""
            {"model":"claude-opus-5-5","content":[{"type":"text","text":"Paris."}],
             "usage":{"input_tokens":20,"output_tokens":4,"cache_read_input_tokens":0,"cache_creation_input_tokens":3000,
                      "cache_creation":{"ephemeral_5m_input_tokens":1000,"ephemeral_1h_input_tokens":2000}}}
            """);

        using var response = await _client.PostAsync("https://api.anthropic.com/v1/messages", Body("""{"model":"claude-opus-5-5","max_tokens":100}"""), Token);

        var span = await SentSpan();
        span["inputTokens"]!.GetValue<long>().ShouldBe(3020);
        Attribute(span, "gen_ai.usage.cache_creation.input_tokens")!.GetValue<long>().ShouldBe(3000);
        Attribute(span, "pulse.usage.cache_creation.long_input_tokens")!.GetValue<long>().ShouldBe(2000);
    }

    [Fact]
    public async Task A_streamed_anthropic_message_with_a_tool_call_is_reassembled()
    {
        string[] events =
        [
            "message_start", """{"type":"message_start","message":{"id":"msg_2","model":"claude-opus-5-5","usage":{"input_tokens":12,"output_tokens":1}}}""",
            "content_block_start", """{"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}""",
            "ping", """{"type": "ping"}""",
            "content_block_delta", """{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"Checking."}}""",
            "content_block_start", """{"type":"content_block_start","index":1,"content_block":{"type":"tool_use","id":"toolu_1","name":"weather","input":{}}}""",
            "content_block_delta", """{"type":"content_block_delta","index":1,"delta":{"type":"input_json_delta","partial_json":"{\"city\":"}}""",
            "content_block_delta", """{"type":"content_block_delta","index":1,"delta":{"type":"input_json_delta","partial_json":"\"Paris\"}"}}""",
            "message_delta", """{"type":"message_delta","delta":{"stop_reason":"tool_use"},"usage":{"output_tokens":25}}""",
            "message_stop", """{"type":"message_stop"}""",
        ];
        // Anthropic names each event, and the lines may end in \r\n.
        var stream = string.Concat(events.Chunk(2).Select(pair => $"event: {pair[0]}\r\ndata: {pair[1]}\r\n\r\n"));
        _provider.Respond = _ => FakeProvider.Events(stream);

        using var response = await Stream("https://api.anthropic.com/v1/messages", """{"model":"claude-opus-5-5","max_tokens":100,"stream":true}""");
        (await ReadAll(response, bufferSize: 5)).ShouldBe(stream);

        var span = await SentSpan();
        span["inputTokens"]!.GetValue<long>().ShouldBe(12);
        span["outputTokens"]!.GetValue<long>().ShouldBe(25);
        span["output"]!.ToJsonString().ShouldBe(
            """{"role":"assistant","content":"Checking.","tool_calls":[{"id":"toolu_1","name":"weather","arguments":{"city":"Paris"}}]}""");
        Attribute(span, "gen_ai.response.finish_reasons")!.GetValue<string>().ShouldBe("tool_use");
    }

    // -- Gemini ----------------------------------------------------------------------------------

    [Fact]
    public async Task A_gemini_call_is_recorded_with_thinking_counted_as_output()
    {
        const string reply = """
            {"responseId":"resp-1","modelVersion":"gemini-2.5-flash-001",
             "candidates":[{"finishReason":"STOP","content":{"role":"model","parts":[{"text":"The user asks for a capital.","thought":true},{"text":"Paris."}]}}],
             "usageMetadata":{"promptTokenCount":30,"candidatesTokenCount":2,"thoughtsTokenCount":10,"cachedContentTokenCount":20,"totalTokenCount":42}}
            """;
        const string contents = """[{"role":"user","parts":[{"text":"Capital of France?"}]}]""";
        _provider.Respond = _ => FakeProvider.Json(reply);

        using var response = await _client.PostAsync(
            "https://generativelanguage.googleapis.com/v1beta/models/gemini-2.5-flash:generateContent",
            Body("""
                {"contents":CONTENTS,"systemInstruction":{"parts":[{"text":"Be brief"}]},
                 "generationConfig":{"temperature":0.2,"topK":40,"maxOutputTokens":200,"thinkingConfig":{"thinkingBudget":512}}}
                """.Replace("CONTENTS", contents, StringComparison.Ordinal)), Token);

        var span = await SentSpan();
        span["name"]!.GetValue<string>().ShouldBe("generate_content gemini-2.5-flash");
        span["provider"]!.GetValue<string>().ShouldBe("google");
        span["model"]!.GetValue<string>().ShouldBe("gemini-2.5-flash"); // the requested id, which Pulse prices
        span["inputTokens"]!.GetValue<long>().ShouldBe(30);
        span["outputTokens"]!.GetValue<long>().ShouldBe(12); // 2 for the answer + 10 for thinking
        span["input"]!.ToJsonString().ShouldBe($$"""{"system":{"parts":[{"text":"Be brief"}]},"contents":{{contents}}}""");
        span["output"]!.ToJsonString().ShouldBe("""{"role":"assistant","content":"Paris."}""");
        span["attributes"]!.ToJsonString().ShouldBe(
            """{"gen_ai.request.temperature":0.2,"gen_ai.request.top_k":40,"gen_ai.request.max_tokens":200,"gen_ai.response.model":"gemini-2.5-flash-001","gen_ai.response.id":"resp-1","gen_ai.usage.cache_read.input_tokens":20,"pulse.usage.reasoning_tokens":10,"gen_ai.response.finish_reasons":"STOP"}""");
    }

    [Theory]
    [InlineData("?alt=sse")]
    [InlineData("")]
    public async Task A_gemini_stream_is_reassembled_from_events_or_from_a_json_array(string query)
    {
        var body = query.Length > 0 ? FakeProvider.Sse(GeminiChunks) : "[" + string.Join(",\r\n", GeminiChunks) + "]";
        _provider.Respond = _ => query.Length > 0 ? FakeProvider.Events(body) : FakeProvider.Json(body);

        using var response = await Stream(
            $"https://generativelanguage.googleapis.com/v1beta/models/gemini-2.5-pro:streamGenerateContent{query}",
            """{"contents":"Weather in Paris?"}""");
        (await ReadAll(response, bufferSize: 64)).ShouldBe(body);

        var span = await SentSpan();
        span["name"]!.GetValue<string>().ShouldBe("generate_content gemini-2.5-pro");
        span["inputTokens"]!.GetValue<long>().ShouldBe(8);
        span["outputTokens"]!.GetValue<long>().ShouldBe(9);
        span["output"]!.ToJsonString().ShouldBe(
            """{"role":"assistant","content":"Checking the weather.","tool_calls":[{"id":"call-1","name":"weather","arguments":{"city":"Paris"}}]}""");
        Attribute(span, "pulse.stream")!.GetValue<bool>().ShouldBeTrue();
        Attribute(span, "gen_ai.response.model")!.GetValue<string>().ShouldBe("gemini-2.5-pro-002");
        Attribute(span, "gen_ai.response.id")!.GetValue<string>().ShouldBe("resp-2");
        Attribute(span, "gen_ai.response.finish_reasons")!.GetValue<string>().ShouldBe("STOP");
        Attribute(span, "pulse.stream.incomplete").ShouldBeNull();
    }

    [Fact]
    public async Task A_gemini_error_wrapped_in_an_array_is_recorded()
    {
        _provider.Respond = _ => FakeProvider.Json(
            """[{"error":{"code":429,"message":"Resource has been exhausted","status":"RESOURCE_EXHAUSTED"}}]""", HttpStatusCode.TooManyRequests);

        using var response = await Stream(
            "https://us-central1-aiplatform.googleapis.com/v1/projects/p/locations/us-central1/publishers/google/models/gemini-2.5-flash:streamGenerateContent",
            """{"contents":"Hi"}""");

        var span = await SentSpan();
        span["provider"]!.GetValue<string>().ShouldBe("google");
        span["model"]!.GetValue<string>().ShouldBe("gemini-2.5-flash");
        span["errorMessage"]!.GetValue<string>().ShouldBe("HTTP 429: Resource has been exhausted");
    }

    // -- the handler -----------------------------------------------------------------------------

    [Fact]
    public async Task Model_calls_are_nested_under_the_current_span()
    {
        await PulseSdk.TraceAsync("answer", async _ =>
        {
            using var response = await _client.PostAsync(OpenAiChatUrl, Body("""{"model":"gpt-5"}"""), Token);
        });

        await PulseSdk.FlushAsync();
        var spans = _pulse.Spans;
        var root = spans.Single(span => span["name"]!.GetValue<string>() == "answer");
        var call = spans.Single(span => span["kind"]!.GetValue<string>() == "llm");
        call["parentSpanId"]!.GetValue<string>().ShouldBe(root["spanId"]!.GetValue<string>());
        PulseSdk.CurrentSpan.ShouldBeNull();
    }

    [Theory]
    [InlineData("GET", "https://api.openai.com/v1/models")]
    [InlineData("GET", "https://api.openai.com/v1/responses/resp_1")]
    [InlineData("POST", "https://api.openai.com/v1/files")]
    [InlineData("POST", "https://api.anthropic.com/v1/messages/count_tokens")]
    public async Task Other_requests_pass_through_untouched(string method, string url)
    {
        using var reply = FakeProvider.Json("{}");
        _provider.Respond = _ => reply;
        using var message = new HttpRequestMessage(new HttpMethod(method), url) { Content = method == "POST" ? Body("{}") : null };

        using var response = await _client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, Token);

        response.Content.ShouldBeSameAs(reply.Content);
        await PulseSdk.FlushAsync();
        _pulse.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task Calls_pass_straight_through_while_Pulse_is_not_sending()
    {
        PulseSdk.Replace(new PulseClient(Config.Disabled));
        using var reply = FakeProvider.Events(FakeProvider.Sse("[DONE]"));
        _provider.Respond = _ => reply;

        using var response = await Stream(OpenAiChatUrl, """{"model":"gpt-5","stream":true}""");

        response.Content.ShouldBeSameAs(reply.Content);
    }

    [Theory]
    [InlineData("https://api.openai.com/v1/chat/completions", null, "openai")]
    [InlineData("https://contoso.openai.azure.com/openai/deployments/gpt-5/chat/completions?api-version=2025-04-01", null, "openai")]
    [InlineData("https://api.anthropic.com/v1/messages", null, "anthropic")]
    [InlineData("https://generativelanguage.googleapis.com/v1beta/models/gemini-2.5-flash:generateContent", null, "google")]
    [InlineData("https://aiplatform.googleapis.com/v1/models/gemini-2.5-flash:generateContent", null, "google")]
    [InlineData("https://api.groq.com/openai/v1/chat/completions", null, "groq")]
    [InlineData("https://api.mistral.ai/v1/chat/completions", null, "mistral")]
    [InlineData("https://api.x.ai/v1/chat/completions", null, "xai")]
    [InlineData("http://localhost:11434/v1/chat/completions", null, "openai")]
    [InlineData("http://127.0.0.1:8000/v1/chat/completions", null, "openai")]
    [InlineData("http://localhost:11434/v1/chat/completions", " Ollama ", "ollama")]
    public void The_provider_comes_from_the_host_unless_it_is_given(string url, string? given, string expected) =>
        Routes.Provider(new Uri(url), OpenAiChat.Instance, given).ShouldBe(expected);

    [Fact]
    public async Task The_given_provider_is_recorded()
    {
        using var client = new HttpClient(new PulseHandler(_provider) { Provider = "Mistral" });

        using var response = await client.PostAsync("https://llm.internal.example/v1/chat/completions", Body("""{"model":"mistral-large"}"""), Token);

        (await SentSpan())["provider"]!.GetValue<string>().ShouldBe("mistral");
    }

    [Fact]
    public async Task A_handler_without_an_inner_handler_creates_one()
    {
        using var handler = new PulseHandler();
        using var invoker = new HttpMessageInvoker(handler);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        using var message = new HttpRequestMessage(HttpMethod.Get, "http://localhost:1/");

        try
        {
            using var response = await invoker.SendAsync(message, cancelled.Token);
        }
        catch (OperationCanceledException)
        {
            // the request never left; only the handler matters here
        }

        handler.InnerHandler.ShouldBeOfType<HttpClientHandler>();
    }

    [Fact]
    public async Task A_request_body_that_is_not_json_is_still_sent_and_recorded()
    {
        using var response = await _client.PostAsync(OpenAiChatUrl, Body("not json"), Token);

        _provider.Requests.Single().Body.ShouldBe("not json");
        var span = await SentSpan();
        span["name"]!.GetValue<string>().ShouldBe("chat");
        span.ContainsKey("input").ShouldBeFalse();
    }

    // -- helpers ---------------------------------------------------------------------------------

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static StringContent Body(string json) => new(json, Encoding.UTF8, "application/json");

    private static JsonNode? Attribute(JsonObject span, string key) => span["attributes"]?[key];

    private static async Task<string> ReadAll(HttpResponseMessage response, int bufferSize = 4096)
    {
        await using var body = await response.Content.ReadAsStreamAsync(Token);
        using var copy = new MemoryStream();
        var buffer = new byte[bufferSize];
        int read;
        while ((read = await body.ReadAsync(buffer, Token)) > 0)
        {
            copy.Write(buffer, 0, read);
        }

        return Encoding.UTF8.GetString(copy.ToArray());
    }

    private async Task<HttpResponseMessage> Stream(string url, string json)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, url) { Content = Body(json) };
        return await _client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, Token);
    }

    private async Task<JsonObject> SentSpan()
    {
        (await PulseSdk.FlushAsync()).ShouldBeTrue();
        return _pulse.Spans.Single();
    }
}
