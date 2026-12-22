using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Time.Testing;

namespace Pulse.Llm.Tests;

[Collection(nameof(SdkState))]
public sealed class ExporterTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 12, 16, 9, 0, 0, TimeSpan.Zero);
    private static readonly string TraceId = Ids.NewTraceId();
    private readonly FakePulse _pulse = new();
    private readonly ListLogger _logger = new();

    public ExporterTests() => Log.Use(_logger);

    public void Dispose()
    {
        Log.Use(null);
        _pulse.Dispose();
    }

    [Fact]
    public async Task Spans_are_sent_as_gzip_json_with_the_key()
    {
        using var exporter = Create();

        exporter.Enqueue(Span("search"));
        (await exporter.FlushAsync()).ShouldBeTrue();

        var request = _pulse.Requests.Single();
        request.Method.ShouldBe(HttpMethod.Post);
        request.Uri.ShouldBe(new Uri("http://pulse.test/v1/spans"));
        request.Headers.ShouldContain("Authorization: Bearer pk_test_key");
        request.Headers.ShouldContain($"User-Agent: pulse-llm-dotnet/{PulseSdk.Version}");
        request.ContentHeaders.ShouldContain("Content-Encoding: gzip");
        request.ContentHeaders.ShouldContain("Content-Type: application/json");
        request.Spans.Single()["name"]!.GetValue<string>().ShouldBe("search");
        exporter.Sent.ShouldBe(1);
    }

    [Fact]
    public void The_body_follows_the_ingest_contract()
    {
        var span = new WireSpan
        {
            TraceId = new string('a', 32),
            SpanId = new string('b', 16),
            ParentSpanId = new string('c', 16),
            Kind = "llm",
            Name = "draft",
            StartedAt = Start,
            EndedAt = Start.AddMilliseconds(1234.5678),
            Status = "error",
            ErrorMessage = "Timeout: slow",
            Provider = "openai",
            Model = "gpt-5-mini",
            InputTokens = 12,
            OutputTokens = 3,
            Input = JsonValue.Create("hi"),
            Output = new JsonObject { ["text"] = "<b>é</b>" },
            Attributes = [new("retries", 2L), new("ratio", 0.5), new("ok", true), new("note", "x"), new("none", null)],
            Trace = new WireTrace { Name = "ticket", UserRef = "u1", Tags = ["a"], Metadata = new JsonObject { ["plan"] = "pro" } },
        };

        var json = Encoding.UTF8.GetString(BatchExporter.Body([span]));

        json.ShouldBe(
            """{"spans":[{"traceId":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","spanId":"bbbbbbbbbbbbbbbb","parentSpanId":"cccccccccccccccc","kind":"llm","name":"draft","startedAt":"2026-12-16T09:00:00.000000Z","endedAt":"2026-12-16T09:00:01.234567Z","status":"error","errorMessage":"Timeout: slow","provider":"openai","model":"gpt-5-mini","inputTokens":12,"outputTokens":3,"input":"hi","output":{"text":"<b>é</b>"},"attributes":{"retries":2,"ratio":0.5,"ok":true,"note":"x","none":null},"trace":{"name":"ticket","userRef":"u1","tags":["a"],"metadata":{"plan":"pro"}}}]}""");
    }

    [Fact]
    public async Task A_full_batch_is_sent_without_waiting_for_the_timer()
    {
        using var exporter = Create(batch: 2, interval: TimeSpan.FromHours(1));

        exporter.Enqueue(Span("a"));
        exporter.Enqueue(Span("b"));

        await Eventually.Until(() => _pulse.Requests.Count == 1);
        _pulse.Spans.Count.ShouldBe(2);
    }

    [Fact]
    public async Task The_timer_sends_what_is_queued()
    {
        var time = new FakeTimeProvider(Start);
        using var exporter = Create(time: time);

        exporter.Enqueue(Span("a"));
        time.Advance(TimeSpan.FromSeconds(2));

        await Eventually.Until(() => _pulse.Requests.Count == 1);
    }

    [Fact]
    public async Task Retry_after_is_honoured()
    {
        var time = new FakeTimeProvider(Start);
        _pulse.Respond = attempt => attempt == 0 ? TooMany(TimeSpan.FromSeconds(7)) : new HttpResponseMessage(HttpStatusCode.Accepted);
        using var exporter = Create(time: time);

        exporter.Enqueue(Span("a"));
        var flushed = exporter.FlushAsync(TimeSpan.FromMinutes(5));
        await Eventually.Until(() => _pulse.Requests.Count == 1);
        var waited = await AdvanceUntil(time, () => _pulse.Requests.Count == 2);

        waited.ShouldBeGreaterThanOrEqualTo(TimeSpan.FromSeconds(7));
        (await flushed).ShouldBeTrue();
        exporter.Sent.ShouldBe(1);
        exporter.Dropped.ShouldBe(0);
    }

    [Fact]
    public async Task Network_errors_are_retried()
    {
        var time = new FakeTimeProvider(Start);
        _pulse.Respond = attempt => attempt == 0 ? throw new HttpRequestException("connection refused") : new HttpResponseMessage(HttpStatusCode.Accepted);
        using var exporter = Create(time: time);

        exporter.Enqueue(Span("a"));
        var flushed = exporter.FlushAsync(TimeSpan.FromMinutes(5));
        await AdvanceUntil(time, () => _pulse.Requests.Count == 2);

        (await flushed).ShouldBeTrue();
        exporter.Sent.ShouldBe(1);
    }

    [Fact]
    public async Task Retries_give_up_after_the_limit()
    {
        var time = new FakeTimeProvider(Start);
        _pulse.Respond = _ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        using var exporter = Create(time: time, retries: 2);

        exporter.Enqueue(Span("a"));
        var flushed = exporter.FlushAsync(TimeSpan.FromMinutes(5));
        await AdvanceUntil(time, () => exporter.Dropped == 1);

        (await flushed).ShouldBeTrue();
        _pulse.Requests.Count.ShouldBe(3);
        _logger.Warnings.ShouldContain("pulse: dropped 1 spans after 3 attempts");
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, " (check the API key)")]
    [InlineData(HttpStatusCode.BadRequest, "")]
    public async Task Client_errors_are_not_retried(HttpStatusCode status, string hint)
    {
        _pulse.Respond = _ => new HttpResponseMessage(status);
        using var exporter = Create();

        exporter.Enqueue(Span("a"));
        (await exporter.FlushAsync()).ShouldBeTrue();

        _pulse.Requests.Count.ShouldBe(1);
        exporter.Dropped.ShouldBe(1);
        _logger.Warnings.ShouldContain($"pulse: Pulse rejected 1 spans with HTTP {(int)status}{hint}; not retrying");
    }

    [Fact]
    public async Task A_full_queue_drops_the_oldest_spans()
    {
        using var exporter = Create(batch: 10, queue: 3, interval: TimeSpan.FromHours(1));

        foreach (var name in new[] { "s0", "s1", "s2", "s3", "s4" })
        {
            exporter.Enqueue(Span(name));
        }

        exporter.Dropped.ShouldBe(2);
        exporter.Queued.ShouldBe(3);
        await exporter.FlushAsync();
        _pulse.Spans.Select(span => span["name"]!.GetValue<string>()).ShouldBe(["s2", "s3", "s4"]);
    }

    [Fact]
    public async Task Batches_over_the_body_limit_are_split()
    {
        using var exporter = Create(batch: 10, interval: TimeSpan.FromHours(1));

        for (var index = 0; index < 4; index++)
        {
            exporter.Enqueue(Span($"s{index}", input: new string('x', 300_000)));
        }

        await exporter.FlushAsync();
        _pulse.Requests.Count.ShouldBe(2);
        _pulse.Requests.ShouldAllBe(request => request.Json.Length < Wire.MaxBodyBytes);
        _pulse.Spans.Count.ShouldBe(4);
    }

    [Fact]
    public async Task Shutdown_drops_what_could_not_be_sent_and_ignores_later_spans()
    {
        var time = new FakeTimeProvider(Start);
        _pulse.Respond = _ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        var exporter = Create(time: time);

        exporter.Enqueue(Span("a"));
        await exporter.ShutdownAsync(TimeSpan.Zero);
        await Eventually.Until(() => exporter.Dropped == 1);
        exporter.Enqueue(Span("late"));
        await exporter.ShutdownAsync();

        exporter.Queued.ShouldBe(0);
        exporter.Sent.ShouldBe(0);
    }

    [Fact]
    public async Task Feedback_is_retried_like_spans_and_then_dropped()
    {
        var time = new FakeTimeProvider(Start);
        HttpStatusCode[] answers = [HttpStatusCode.ServiceUnavailable, HttpStatusCode.NoContent, HttpStatusCode.ServiceUnavailable, HttpStatusCode.ServiceUnavailable, HttpStatusCode.BadRequest];
        _pulse.RespondToFeedback = attempt => new HttpResponseMessage(answers[attempt]);
        using var exporter = Create(retries: 1, time: time);

        foreach (var rating in new[] { "up", "down", "none" })
        {
            exporter.EnqueueFeedback(new WireFeedback(TraceId, rating, null));
        }

        var flushed = exporter.FlushAsync(TimeSpan.FromMinutes(5));
        await AdvanceUntil(time, () => _pulse.FeedbackRequests.Count == 5);

        (await flushed).ShouldBeTrue();
        _pulse.FeedbackRequests.Select(request => request.Body["rating"]!.GetValue<string>()).ShouldBe(["up", "up", "down", "down", "none"]);
        exporter.DroppedFeedback.ShouldBe(2); // one gave up, one was rejected
        exporter.Dropped.ShouldBe(0);
        _logger.Warnings.ShouldBe(["pulse: dropped a user's feedback after 2 attempts", "pulse: Pulse rejected a user's feedback with HTTP 400; not retrying"]);
    }

    [Fact]
    public async Task Spans_and_feedback_take_turns()
    {
        List<string> order = [];
        _pulse.Respond = _ =>
        {
            order.Add("spans");
            return new HttpResponseMessage(HttpStatusCode.Accepted);
        };
        _pulse.RespondToFeedback = _ =>
        {
            order.Add("feedback");
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        };
        using var exporter = Create(batch: 2, interval: TimeSpan.FromHours(1));

        exporter.EnqueueFeedback(new WireFeedback(TraceId, "up", null));
        exporter.EnqueueFeedback(new WireFeedback(TraceId, "up", null));
        exporter.EnqueueFeedback(new WireFeedback(TraceId, "up", null));
        exporter.Enqueue(Span("a"));
        exporter.Queued.ShouldBe(4);
        (await exporter.FlushAsync()).ShouldBeTrue();

        order.ShouldBe(["spans", "feedback", "feedback", "feedback"]);
    }

    [Fact]
    public async Task The_feedback_queue_is_bounded_and_dropped_at_shutdown()
    {
        var exporter = Create(interval: TimeSpan.FromHours(1));
        for (var index = 0; index < 1_005; index++)
        {
            exporter.EnqueueFeedback(new WireFeedback(TraceId, "up", null));
        }

        exporter.Queued.ShouldBe(1_000);
        exporter.DroppedFeedback.ShouldBe(5);

        exporter.Dispose();
        exporter.EnqueueFeedback(new WireFeedback(TraceId, "up", null));

        exporter.Queued.ShouldBe(0);
        exporter.DroppedFeedback.ShouldBe(1_005);
        _logger.Warnings.ShouldBe(["pulse: dropped feedback on 1000 answers that could not be sent before shutdown"]);
        (await exporter.FlushAsync()).ShouldBeTrue();
    }

    [Fact]
    public async Task Flushing_nothing_finishes_at_once()
    {
        using var exporter = Create(time: new FakeTimeProvider(Start));

        (await exporter.FlushAsync()).ShouldBeTrue();
        _pulse.Requests.ShouldBeEmpty();
    }

    [Fact]
    public void Retry_after_accepts_seconds_and_dates()
    {
        BatchExporter.RetryAfter(new RetryConditionHeaderValue(TimeSpan.FromSeconds(3)), Start).ShouldBe(TimeSpan.FromSeconds(3));
        BatchExporter.RetryAfter(new RetryConditionHeaderValue(Start.AddSeconds(10)), Start).ShouldBe(TimeSpan.FromSeconds(10));
        BatchExporter.RetryAfter(new RetryConditionHeaderValue(Start.AddSeconds(-10)), Start).ShouldBe(TimeSpan.Zero);
        BatchExporter.RetryAfter(null, Start).ShouldBeNull();
    }

    private BatchExporter Create(int batch = 100, int queue = 10_000, int retries = 5, TimeSpan? interval = null, TimeProvider? time = null) =>
        new(
            new ExporterOptions(
                new Uri("http://pulse.test/v1/spans"),
                new Uri("http://pulse.test/v1/feedback"),
                "pk_test_key",
                interval ?? TimeSpan.FromSeconds(2),
                batch,
                queue,
                retries,
                TimeSpan.FromSeconds(10),
                TimeSpan.FromSeconds(5)),
            _pulse,
            time,
            random: () => 0);

    private static WireSpan Span(string name, string? input = null) => new()
    {
        TraceId = Ids.NewTraceId(),
        SpanId = Ids.NewSpanId(),
        Kind = "chain",
        Name = name,
        StartedAt = Start,
        EndedAt = Start.AddSeconds(1),
        Status = "ok",
        Input = input is null ? null : JsonValue.Create(input),
    };

    private static HttpResponseMessage TooMany(TimeSpan retryAfter)
    {
        var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        response.Headers.RetryAfter = new RetryConditionHeaderValue(retryAfter);
        return response;
    }

    /// <summary>Moves fake time a second at a time until <paramref name="condition"/> holds; returns how far it moved.</summary>
    private static async Task<TimeSpan> AdvanceUntil(FakeTimeProvider time, Func<bool> condition)
    {
        var moved = TimeSpan.Zero;
        var deadline = Environment.TickCount64 + 10_000;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline)
            {
                throw new TimeoutException("the condition did not come true in time");
            }

            await Task.Delay(20);
            time.Advance(TimeSpan.FromSeconds(1));
            moved += TimeSpan.FromSeconds(1);
        }

        return moved;
    }
}
