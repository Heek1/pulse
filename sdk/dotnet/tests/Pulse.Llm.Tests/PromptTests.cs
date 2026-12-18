using System.Text;
using System.Text.Json.Nodes;

namespace Pulse.Llm.Tests;

[Collection(nameof(SdkState))]
public sealed class PromptTests : IDisposable
{
    private readonly FakePulse _pulse = new();
    private readonly ListLogger _logger = new();

    public PromptTests()
    {
        Log.Use(_logger);
        PulseSdk.Replace(TestClients.Create(_pulse));
    }

    public void Dispose()
    {
        PulseSdk.Replace(new PulseClient(Config.Disabled));
        Log.Use(null);
        _pulse.Dispose();
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Model_calls_through_the_handler_carry_the_prompt_and_the_spans_around_them_do_not()
    {
        var provider = new FakeProvider
        {
            Respond = _ => FakeProvider.Json("""{"model":"gpt-5","choices":[{"index":0,"message":{"role":"assistant","content":"Paris."},"finish_reason":"stop"}]}"""),
        };
        using var client = new HttpClient(new PulseHandler(provider));

        await PulseSdk.TraceAsync("support", async _ =>
        {
            using (PulseSdk.Prompt("answer_ticket", "4"))
            {
                using var body = new StringContent("""{"model":"gpt-5","messages":[]}""", Encoding.UTF8, "application/json");
                using var response = await client.PostAsync("https://api.openai.com/v1/chat/completions", body, Token);
            }
        });

        var spans = await SentAsync();
        PromptOf(spans["chat gpt-5"]).ShouldBe(("answer_ticket", "4"));
        PromptOf(spans["support"]).ShouldBe((null, null));
    }

    [Fact]
    public async Task Only_llm_spans_get_the_prompt()
    {
        using (PulseSdk.Prompt("answer_ticket"))
        {
            PulseSdk.Span("search", PulseSpanKind.Retrieval, _ => { });
            PulseSdk.Span("own call", PulseSpanKind.Llm, _ => { });
        }

        var spans = await SentAsync();
        PromptOf(spans["search"]).ShouldBe((null, null));
        PromptOf(spans["own call"]).ShouldBe(("answer_ticket", null));
    }

    [Fact]
    public async Task The_innermost_block_wins_and_the_outer_one_comes_back()
    {
        using (PulseSdk.Prompt("answer_ticket", "4"))
        {
            using (PulseSdk.Prompt("classify_ticket", 2))
            {
                PulseSdk.Span("classify", PulseSpanKind.Llm, _ => { });
            }

            PulseSdk.Span("answer", PulseSpanKind.Llm, _ => { });
        }

        PulseSdk.Span("after", PulseSpanKind.Llm, _ => { });

        var spans = await SentAsync();
        PromptOf(spans["classify"]).ShouldBe(("classify_ticket", "2"));
        PromptOf(spans["answer"]).ShouldBe(("answer_ticket", "4"));
        PromptOf(spans["after"]).ShouldBe((null, null));
        PromptScope.Current.ShouldBeNull();
    }

    [Fact]
    public async Task A_block_follows_await_and_concurrent_work_keeps_its_own()
    {
        static async Task CallAsync(string prompt, string span)
        {
            using (PulseSdk.Prompt(prompt, "1"))
            {
                await Task.Yield();
                await PulseSdk.SpanAsync(span, PulseSpanKind.Llm, async _ => await Task.Delay(5, Token));
            }
        }

        await Task.WhenAll(CallAsync("answer_ticket", "answer"), CallAsync("classify_ticket", "classify"));

        var spans = await SentAsync();
        PromptOf(spans["answer"]).ShouldBe(("answer_ticket", "1"));
        PromptOf(spans["classify"]).ShouldBe(("classify_ticket", "1"));
        PromptScope.Current.ShouldBeNull();
    }

    [Fact]
    public async Task Labels_are_trimmed_and_kept_at_their_limits()
    {
        using (PulseSdk.Prompt("  answer_ticket ", " 2026-12-18 "))
        {
            PulseSdk.Span("trimmed", PulseSpanKind.Llm, _ => { });
        }

        using (PulseSdk.Prompt(new string('n', 128), new string('v', 64)))
        {
            PulseSdk.Span("long", PulseSpanKind.Llm, _ => { });
        }

        var spans = await SentAsync();
        PromptOf(spans["trimmed"]).ShouldBe(("answer_ticket", "2026-12-18"));
        PromptOf(spans["long"]).ShouldBe((new string('n', 128), new string('v', 64)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("line\nbreak")]
    [InlineData("vvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvv")]
    public async Task An_unusable_version_is_left_out_with_a_warning(string version)
    {
        using (PulseSdk.Prompt("answer_ticket", version))
        {
            PulseSdk.Span("call", PulseSpanKind.Llm, _ => { });
        }

        var spans = await SentAsync();
        PromptOf(spans["call"]).ShouldBe(("answer_ticket", null));
        _logger.Warnings.ShouldContain(warning => warning.Contains("prompt version", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_negative_version_is_left_out_with_a_warning()
    {
        using (PulseSdk.Prompt("answer_ticket", -1))
        {
            PulseSdk.Span("call", PulseSpanKind.Llm, _ => { });
        }

        var spans = await SentAsync();
        PromptOf(spans["call"]).ShouldBe(("answer_ticket", null));
        _logger.Warnings.ShouldContain(warning => warning.Contains("prompt version", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("tab\there")]
    [InlineData(null)]
    public async Task An_unusable_name_records_no_prompt_and_keeps_the_outer_one(string? name)
    {
        using (PulseSdk.Prompt("answer_ticket", "4"))
        {
            using (PulseSdk.Prompt(name!, "9"))
            {
                PulseSdk.Span("call", PulseSpanKind.Llm, _ => { });
            }

            PromptScope.Current.ShouldBe(new PromptRef("answer_ticket", "4"));
        }

        var spans = await SentAsync();
        PromptOf(spans["call"]).ShouldBe(("answer_ticket", "4"));
        _logger.Warnings.ShouldContain(warning => warning.Contains("prompt name", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_name_over_its_limit_records_no_prompt()
    {
        using (PulseSdk.Prompt(new string('n', 129), "1"))
        {
            PulseSdk.Span("call", PulseSpanKind.Llm, _ => { });
        }

        var spans = await SentAsync();
        PromptOf(spans["call"]).ShouldBe((null, null));
    }

    [Fact]
    public void Prompt_blocks_cost_nothing_without_a_key()
    {
        PulseSdk.Replace(new PulseClient(Config.Disabled));

        using (PulseSdk.Prompt("answer_ticket", "4"))
        {
            using var span = PulseSdk.StartSpan("call", PulseSpanKind.Llm);
            span.Attributes[PromptRef.NameAttribute].ShouldBe("answer_ticket");
            span.Attributes[PromptRef.VersionAttribute].ShouldBe("4");
        }
    }

    private static (string? Name, string? Version) PromptOf(JsonObject span) =>
        (span["attributes"]?[PromptRef.NameAttribute]?.GetValue<string>(), span["attributes"]?[PromptRef.VersionAttribute]?.GetValue<string>());

    private async Task<Dictionary<string, JsonObject>> SentAsync()
    {
        (await PulseSdk.FlushAsync()).ShouldBeTrue();
        return _pulse.Spans.ToDictionary(span => span["name"]!.GetValue<string>());
    }
}
