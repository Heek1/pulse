using System.Text;
using System.Text.Json.Nodes;

namespace Pulse.Llm.Tests;

/// <summary>Budget Guard applied by <see cref="PulseHandler"/> to calls on their way to the provider.</summary>
[Collection(nameof(SdkState))]
public sealed class GuardedCallTests : IDisposable
{
    private const string OpenAiChatUrl = "https://api.openai.com/v1/chat/completions";
    private const string Messages = """[{"role":"user","content":"Capital of France?"}]""";
    private const string ChatReply = """
        {"id":"chatcmpl-1","model":"gpt-4.1","choices":[{"index":0,"finish_reason":"stop","message":{"role":"assistant","content":"Paris."}}],
         "usage":{"prompt_tokens":20,"completion_tokens":2}}
        """;

    private readonly FakePulse _pulse = new();
    private readonly FakeProvider _provider = new();
    private readonly ListLogger _logger = new();
    private readonly HttpClient _client;

    public GuardedCallTests()
    {
        Log.Use(_logger);
        _client = new HttpClient(new PulseHandler(_provider));
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _client.Dispose();
        PulseSdk.Replace(new PulseClient(Config.Disabled));
        Log.Use(null);
        _pulse.Dispose();
    }

    [Fact]
    public async Task A_blocked_call_never_reaches_the_provider_and_is_recorded_as_failed()
    {
        await Guarded(GuardTests.Exceeded("block"));
        _provider.Respond = _ => FakeProvider.Json(ChatReply);

        var error = await Should.ThrowAsync<BudgetExceededException>(
            () => _client.PostAsync(OpenAiChatUrl, Body($$"""{"model":"gpt-4.1","messages":{{Messages}}}"""), Token));
        error.Message.ShouldBe("Pulse Budget Guard: the daily budget of $25.00 is used up ($25.37 spent), so openai/gpt-4.1 was not called.");
        await Should.ThrowAsync<BudgetExceededException>(
            () => _client.PostAsync(OpenAiChatUrl, Body($$"""{"model":"gpt-4.1","messages":{{Messages}},"stream":true}"""), Token));

        _provider.Requests.ShouldBeEmpty();
        var spans = await SentSpans();
        spans.Count.ShouldBe(2);
        var span = spans[0];
        span["kind"]!.GetValue<string>().ShouldBe("llm");
        span["provider"]!.GetValue<string>().ShouldBe("openai");
        span["model"]!.GetValue<string>().ShouldBe("gpt-4.1");
        span["status"]!.GetValue<string>().ShouldBe("error");
        span["errorMessage"]!.GetValue<string>().ShouldContain("Pulse Budget Guard: the daily budget of $25.00 is used up");
        Attribute(span, "pulse.guard.action").ShouldBe("block");
        Attribute(span, "pulse.guard.reason").ShouldBe("exceeded");
        Attribute(span, "pulse.guard.period").ShouldBe("day");
        Attribute(span, "pulse.guard.requested_model").ShouldBeNull();
    }

    [Fact]
    public async Task A_downgraded_call_goes_to_the_cheaper_model_with_the_rest_of_the_body_unchanged()
    {
        await Guarded(GuardTests.Exceeded("downgrade"));
        _provider.Respond = _ => FakeProvider.Json("""
            {"id":"msg_1","model":"claude-haiku-4-5","content":[{"type":"text","text":"Paris."}],"usage":{"input_tokens":9,"output_tokens":2}}
            """);

        using var response = await _client.PostAsync(
            "https://api.anthropic.com/v1/messages",
            Body($$"""{"model":"claude-sonnet-4-5-20250929","max_tokens":50,"messages":{{Messages}}}"""),
            Token);

        response.EnsureSuccessStatusCode();
        var (request, body) = _provider.Requests.Single();
        body.ShouldBe($$"""{"model":"claude-haiku-4-5","max_tokens":50,"messages":{{Messages}}}""");
        request.Content!.Headers.ContentType!.MediaType.ShouldBe("application/json");
        request.Content.Headers.ContentLength.ShouldBe(Encoding.UTF8.GetByteCount(body));
        var span = (await SentSpans()).Single();
        span["name"]!.GetValue<string>().ShouldBe("chat claude-haiku-4-5");
        span["model"]!.GetValue<string>().ShouldBe("claude-haiku-4-5");
        span["status"]!.GetValue<string>().ShouldBe("ok");
        Attribute(span, "pulse.guard.action").ShouldBe("downgrade");
        Attribute(span, "pulse.guard.reason").ShouldBe("exceeded");
        Attribute(span, "pulse.guard.period").ShouldBe("day");
        Attribute(span, "pulse.guard.requested_model").ShouldBe("claude-sonnet-4-5-20250929");
        _logger.Warnings.ShouldBe(["pulse: the daily budget of $25.00 is used up; calling anthropic/claude-haiku-4-5 instead of claude-sonnet-4-5-20250929"]);
    }

    [Fact]
    public async Task A_downgraded_Gemini_call_goes_to_the_cheaper_model_in_its_path()
    {
        await Guarded(GuardTests.Exceeded("downgrade"));
        _provider.Respond = _ => FakeProvider.Events(FakeProvider.Sse("""{"candidates":[{"finishReason":"STOP","content":{"parts":[{"text":"Paris."}]}}]}"""));
        const string request = """{"contents":[{"role":"user","parts":[{"text":"Capital of France?"}]}]}""";

        using var response = await _client.PostAsync(
            "https://generativelanguage.googleapis.com/v1beta/models/gemini-2.5-pro:streamGenerateContent?alt=sse",
            Body(request),
            Token);
        await response.Content.ReadAsStringAsync(Token);

        var sent = _provider.Requests.Single();
        sent.Request.RequestUri.ShouldBe(new Uri("https://generativelanguage.googleapis.com/v1beta/models/gemini-2.5-flash:streamGenerateContent?alt=sse"));
        sent.Body.ShouldBe(request);
        var span = (await SentSpans()).Single();
        span["provider"]!.GetValue<string>().ShouldBe("google");
        span["name"]!.GetValue<string>().ShouldBe("generate_content gemini-2.5-flash");
        Attribute(span, "pulse.guard.action").ShouldBe("downgrade");
        Attribute(span, "pulse.guard.requested_model").ShouldBe("gemini-2.5-pro");
    }

    [Fact]
    public async Task A_warned_call_runs_and_is_marked()
    {
        await Guarded(GuardTests.Exceeded("warn"));
        _provider.Respond = _ => FakeProvider.Json(ChatReply);

        using var response = await _client.PostAsync(OpenAiChatUrl, Body($$"""{"model":"gpt-4.1","messages":{{Messages}}}"""), Token);

        (await response.Content.ReadAsStringAsync(Token)).ShouldBe(ChatReply);
        var span = (await SentSpans()).Single();
        span["status"]!.GetValue<string>().ShouldBe("ok");
        Attribute(span, "pulse.guard.action").ShouldBe("warn");
        Attribute(span, "pulse.guard.reason").ShouldBe("exceeded");
        _logger.Warnings.ShouldBe(["pulse: the daily budget of $25.00 is used up; calls continue"]);
    }

    [Fact]
    public async Task A_call_within_budget_is_left_untouched()
    {
        await Guarded(GuardTests.Exceeded("block", ("state", "nearing")));
        _provider.Respond = _ => FakeProvider.Json(ChatReply);
        var request = $$"""{"model":"gpt-4.1","messages":{{Messages}}}""";

        using var response = await _client.PostAsync(OpenAiChatUrl, Body(request), Token);

        _provider.Requests.Single().Body.ShouldBe(request);
        var attributes = (await SentSpans()).Single()["attributes"]!.AsObject();
        attributes.Select(attribute => attribute.Key).Where(key => key.StartsWith("pulse.guard", StringComparison.Ordinal)).ShouldBeEmpty();
        _logger.Warnings.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_call_that_is_not_sampled_is_still_guarded()
    {
        await Guarded(GuardTests.Exceeded("block"), options => options.SampleRate = 0);

        await Should.ThrowAsync<BudgetExceededException>(
            () => _client.PostAsync(OpenAiChatUrl, Body($$"""{"model":"gpt-4.1","messages":{{Messages}}}"""), Token));

        _provider.Requests.ShouldBeEmpty();
        (await SentSpans()).ShouldBeEmpty();
    }

    [Fact]
    public async Task Synchronous_sends_are_guarded_too()
    {
        await Guarded(GuardTests.Exceeded("downgrade"));
        _provider.Respond = _ => FakeProvider.Json(ChatReply);

        using (var request = new HttpRequestMessage(HttpMethod.Post, OpenAiChatUrl) { Content = Body($$"""{"model":"gpt-4.1","messages":{{Messages}}}""") })
        using (_client.Send(request, Token))
        {
        }

        _provider.Requests.Single().Body.ShouldBe($$"""{"model":"gpt-4.1-mini","messages":{{Messages}}}""");

        _pulse.Guard = _ => FakePulse.GuardAnswer(GuardTests.Exceeded("block"));
        await PulseSdk.Active.Guard!.RefreshAsync(Token);
        using var blocked = new HttpRequestMessage(HttpMethod.Post, OpenAiChatUrl) { Content = Body($$"""{"model":"gpt-4.1","messages":{{Messages}}}""") };
        Should.Throw<BudgetExceededException>(() => _client.Send(blocked, Token));
        _provider.Requests.Count.ShouldBe(1);
    }

    [Fact]
    public async Task A_call_runs_as_asked_when_the_guard_is_off()
    {
        await Guarded(GuardTests.Exceeded("block"), options => options.Guard = false);
        _provider.Respond = _ => FakeProvider.Json(ChatReply);

        using var response = await _client.PostAsync(OpenAiChatUrl, Body($$"""{"model":"gpt-4.1","messages":{{Messages}}}"""), Token);

        response.EnsureSuccessStatusCode();
        _pulse.GuardRequests.ShouldBeEmpty();
        Attribute((await SentSpans()).Single(), "pulse.guard.action").ShouldBeNull();
    }

    private static StringContent Body(string json) => new(json, Encoding.UTF8, "application/json");

    private static string? Attribute(JsonObject span, string key) => span["attributes"]?[key]?.GetValue<string>();

    /// <summary>Makes a client whose guard has read <paramref name="state"/> the active one.</summary>
    private async Task Guarded(string state, Action<PulseOptions>? configure = null)
    {
        _pulse.Guard = _ => FakePulse.GuardAnswer(state);
        var client = TestClients.Create(_pulse, configure);
        PulseSdk.Replace(client);
        if (client.Guard is { } guard)
        {
            await Eventually.Until(() => guard.State is not null);
        }
    }

    private async Task<IReadOnlyList<JsonObject>> SentSpans()
    {
        (await PulseSdk.FlushAsync()).ShouldBeTrue();
        return _pulse.Spans;
    }
}
