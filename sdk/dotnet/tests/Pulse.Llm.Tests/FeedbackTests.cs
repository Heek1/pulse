using System.Text.Json.Nodes;

namespace Pulse.Llm.Tests;

[Collection(nameof(SdkState))]
public sealed class FeedbackTests : IDisposable
{
    private const string Trace = "4bf92f3577b34da6a3ce929d0e0e4736";
    private readonly FakePulse _pulse = new();
    private readonly ListLogger _logger = new();

    public FeedbackTests()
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

    [Fact]
    public async Task A_rating_reaches_the_feedback_endpoint_with_the_key()
    {
        PulseSdk.Feedback(Trace, FeedbackRating.Down, "  It answered <another> question, é.\n");
        PulseSdk.Feedback(Trace.ToUpperInvariant(), FeedbackRating.Up);
        PulseSdk.Feedback(Trace, FeedbackRating.None, "never mind");

        (await SentAsync()).ShouldBe(
        [
            $$"""{"traceId":"{{Trace}}","rating":"down","comment":"It answered <another> question, é."}""",
            $$"""{"traceId":"{{Trace}}","rating":"up"}""",
            $$"""{"traceId":"{{Trace}}","rating":"none"}""",
        ]);
        var request = _pulse.FeedbackRequests[0];
        request.Method.ShouldBe(HttpMethod.Post);
        request.Uri.ShouldBe(new Uri("http://pulse.test/v1/feedback"));
        request.Headers.ShouldContain("Authorization: Bearer pk_test_key");
    }

    [Fact]
    public async Task The_current_trace_id_is_that_of_the_answer()
    {
        PulseSdk.CurrentTraceId.ShouldBeNull();

        List<string?> ids = [];
        await PulseSdk.TraceAsync("answer_ticket", async _ =>
        {
            ids.Add(PulseSdk.CurrentTraceId);
            await Task.Yield();
            PulseSdk.Span("search", PulseSpanKind.Retrieval, _ => ids.Add(PulseSdk.CurrentTraceId));
        });

        PulseSdk.CurrentTraceId.ShouldBeNull();
        await PulseSdk.FlushAsync();
        _pulse.Spans.Select(span => span["traceId"]!.GetValue<string>()).ShouldBe(ids);
    }

    [Fact]
    public async Task A_trace_that_is_not_recorded_has_no_id_and_its_feedback_does_nothing()
    {
        PulseSdk.Replace(TestClients.Create(_pulse, options => options.SampleRate = 0));
        PulseSdk.Span("sampled out", PulseSpanKind.Chain, _ =>
        {
            PulseSdk.CurrentTraceId.ShouldBeNull();
            PulseSdk.Feedback(PulseSdk.CurrentTraceId, FeedbackRating.Up);
        });
        (await SentAsync()).ShouldBeEmpty();

        PulseSdk.Replace(new PulseClient(Config.Disabled));
        PulseSdk.Span("off", PulseSpanKind.Chain, _ => PulseSdk.CurrentTraceId.ShouldBeNull());
        PulseSdk.Feedback(Trace, FeedbackRating.Up);

        (await SentAsync()).ShouldBeEmpty();
        _logger.Warnings.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_comment_is_masked_before_it_is_cut()
    {
        // The address crosses the limit: cutting first would leave most of it unmasked.
        PulseSdk.Feedback(Trace, FeedbackRating.Down, new string('x', 1_990) + " anna.kovalenko@example.com");
        PulseSdk.Feedback(Trace, FeedbackRating.Down, "Write to anna@example.com. " + new string('y', 100_000));
        PulseSdk.Feedback(Trace, FeedbackRating.Down, new string('x', 1_998) + "👍👍");
        PulseSdk.Feedback(Trace, FeedbackRating.Down, "half \ud83d");

        var comments = (await SentAsync()).Select(body => JsonNode.Parse(body)!["comment"]!.GetValue<string>()).ToList();
        comments[0].Length.ShouldBe(2_000);
        comments[0].ShouldStartWith(new string('x', 1_990) + " <email:");
        comments[1].Length.ShouldBe(2_000);
        comments[1].ShouldStartWith("Write to <email:");
        comments[1].ShouldEndWith("y…");
        comments[2].ShouldBe(new string('x', 1_998) + "…");
        comments[3].ShouldBe("half \ufffd");
    }

    [Fact]
    public async Task Without_content_capture_only_the_rating_is_sent()
    {
        PulseSdk.Replace(TestClients.Create(_pulse, options => options.CaptureContent = false));
        PulseSdk.Feedback(Trace, FeedbackRating.Down, "Private words.");
        PulseSdk.Feedback(Trace, FeedbackRating.Up, "   ");

        (await SentAsync()).ShouldBe([$$"""{"traceId":"{{Trace}}","rating":"down"}""", $$"""{"traceId":"{{Trace}}","rating":"up"}"""]);
    }

    [Theory]
    [InlineData("evil\nid", FeedbackRating.Up, "trace id")]
    [InlineData("00000000000000000000000000000000", FeedbackRating.Up, "trace id")]
    [InlineData(Trace + "\n", FeedbackRating.Up, "trace id")]
    [InlineData(Trace, (FeedbackRating)7, "rating")]
    public async Task A_value_Pulse_cannot_use_is_a_warning_that_does_not_repeat_it(string traceId, FeedbackRating rating, string warning)
    {
        PulseSdk.Feedback(traceId, rating);

        (await SentAsync()).ShouldBeEmpty();
        var message = _logger.Warnings.ShouldHaveSingleItem();
        message.ShouldContain(warning);
        message.ShouldNotContain("evil");
        message.ShouldNotContain("7");
    }

    private async Task<IReadOnlyList<string>> SentAsync()
    {
        (await PulseSdk.FlushAsync()).ShouldBeTrue();
        return [.. _pulse.FeedbackRequests.Select(request => System.Text.Encoding.UTF8.GetString(request.Json))];
    }
}
