using System.Text.Json.Nodes;
using Microsoft.Extensions.Time.Testing;

namespace Pulse.Llm.Tests;

[Collection(nameof(SdkState))]
public sealed class TracingTests : IDisposable
{
    private readonly FakePulse _pulse = new();
    private readonly ListLogger _logger = new();

    public TracingTests()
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
    public async Task Spans_started_inside_a_trace_belong_to_it_across_await()
    {
        var options = new PulseTraceOptions
        {
            Name = "answer_ticket",
            UserRef = "user-42",
            SessionRef = "chat-7",
            Tags = ["support", "support", "beta"],
            Metadata = new Dictionary<string, object?> { ["plan"] = "pro", ["seats"] = 3 },
        };

        var answer = await PulseSdk.TraceAsync(options, async trace =>
        {
            await PulseSdk.SpanAsync("search", PulseSpanKind.Retrieval, async span =>
            {
                await Task.Yield();
                span.SetAttribute("documents", 5);
                PulseSdk.CurrentSpan.ShouldBeSameAs(span);
            });
            PulseSdk.CurrentSpan.ShouldBeSameAs(trace);
            return await PulseSdk.SpanAsync("draft", PulseSpanKind.Llm, span =>
            {
                span.SetModel("OpenAI", "gpt-5-mini");
                span.SetUsage(812, 164);
                span.SetInput(new { messages = new[] { new { role = "user", content = "Where is my order?" } } });
                span.SetOutput("It ships tomorrow.");
                return Task.FromResult("It ships tomorrow.");
            });
        });

        answer.ShouldBe("It ships tomorrow.");
        PulseSdk.CurrentSpan.ShouldBeNull();
        (await PulseSdk.FlushAsync()).ShouldBeTrue();
        var spans = _pulse.Spans;
        spans.Count.ShouldBe(3);
        var root = spans.Single(span => span["name"]!.GetValue<string>() == "answer_ticket");
        var search = spans.Single(span => span["name"]!.GetValue<string>() == "search");
        var draft = spans.Single(span => span["name"]!.GetValue<string>() == "draft");
        root.ContainsKey("parentSpanId").ShouldBeFalse();
        root["trace"]!.ToJsonString().ShouldBe("""{"name":"answer_ticket","userRef":"user-42","sessionRef":"chat-7","tags":["support","beta"],"metadata":{"plan":"pro","seats":3}}""");
        search["parentSpanId"]!.GetValue<string>().ShouldBe(root["spanId"]!.GetValue<string>());
        search["traceId"]!.GetValue<string>().ShouldBe(root["traceId"]!.GetValue<string>());
        search["kind"]!.GetValue<string>().ShouldBe("retrieval");
        search["attributes"]!.ToJsonString().ShouldBe("""{"documents":5}""");
        search.ContainsKey("trace").ShouldBeFalse();
        draft["provider"]!.GetValue<string>().ShouldBe("openai");
        draft["model"]!.GetValue<string>().ShouldBe("gpt-5-mini");
        draft["inputTokens"]!.GetValue<long>().ShouldBe(812);
        draft["outputTokens"]!.GetValue<long>().ShouldBe(164);
        draft["input"]!.ToJsonString().ShouldBe("""{"messages":[{"role":"user","content":"Where is my order?"}]}""");
        draft["output"]!.GetValue<string>().ShouldBe("It ships tomorrow.");
        draft["status"]!.GetValue<string>().ShouldBe("ok");
    }

    [Fact]
    public async Task An_exception_marks_the_span_failed_and_reaches_the_caller_unchanged()
    {
        var thrown = new InvalidOperationException("the index is offline");

        var caught = await Should.ThrowAsync<InvalidOperationException>(() => PulseSdk.SpanAsync("search", _ => Task.FromException(thrown)));

        caught.ShouldBeSameAs(thrown);
        await PulseSdk.FlushAsync();
        var span = _pulse.Spans.Single();
        span["status"]!.GetValue<string>().ShouldBe("error");
        span["errorMessage"]!.GetValue<string>().ShouldBe("InvalidOperationException: the index is offline");
    }

    [Fact]
    public void Synchronous_work_is_traced_too()
    {
        var length = PulseSdk.Trace(new PulseTraceOptions { Name = "count" }, trace => PulseSdk.Span("measure", PulseSpanKind.Tool, span => "four".Length));
        Should.Throw<FormatException>(() => PulseSdk.Span("parse", PulseSpanKind.Tool, _ => throw new FormatException("bad")));

        length.ShouldBe(4);
        PulseSdk.CurrentSpan.ShouldBeNull();
    }

    [Fact]
    public async Task Async_work_given_to_the_synchronous_overload_ends_with_its_task()
    {
        var release = new TaskCompletionSource();
        var task = PulseSdk.Trace(new PulseTraceOptions { Name = "late" }, async trace => await release.Task);

        (await PulseSdk.FlushAsync()).ShouldBeTrue();
        _pulse.Spans.ShouldBeEmpty();
        release.SetResult();
        await task;
        await Eventually.Until(() => PulseSdk.Active.Exporter!.Queued == 1 || _pulse.Spans.Count == 1);
        await PulseSdk.FlushAsync();
        _pulse.Spans.Single()["name"]!.GetValue<string>().ShouldBe("late");
    }

    [Fact]
    public async Task Using_spans_end_when_disposed_and_make_their_parent_current_again()
    {
        using (var trace = PulseSdk.StartTrace(new PulseTraceOptions { Name = "job" }))
        {
            using (var step = PulseSdk.StartSpan("step", PulseSpanKind.Tool))
            {
                PulseSdk.CurrentSpan.ShouldBeSameAs(step);
                step.ParentSpanId.ShouldBe(trace.SpanId);
            }

            PulseSdk.CurrentSpan.ShouldBeSameAs(trace);
        }

        PulseSdk.CurrentSpan.ShouldBeNull();
        await PulseSdk.FlushAsync();
        _pulse.Spans.Select(span => span["name"]!.GetValue<string>()).ShouldBe(["step", "job"]);
    }

    [Fact]
    public async Task Concurrent_traces_never_mix()
    {
        async Task<(string Trace, string? Parent)> Run(string name) =>
            await PulseSdk.TraceAsync(name, async trace =>
            {
                await Task.Delay(10);
                var child = await PulseSdk.SpanAsync("child", span => Task.FromResult(span.ParentSpanId));
                return (trace.SpanId, child);
            });

        var results = await Task.WhenAll(Run("a"), Run("b"), Run("c"));

        results.ShouldAllBe(result => result.Trace == result.Parent);
    }

    [Fact]
    public async Task Unsampled_traces_run_but_send_nothing()
    {
        PulseSdk.Replace(TestClients.Create(_pulse, options => options.SampleRate = 0));

        var result = await PulseSdk.TraceAsync("skipped", trace =>
        {
            trace.IsRecording.ShouldBeFalse();
            trace.SetInput("not copied");
            return Task.FromResult(42);
        });

        result.ShouldBe(42);
        await PulseSdk.FlushAsync();
        _pulse.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task Without_content_capture_only_timings_and_tokens_are_sent()
    {
        PulseSdk.Replace(TestClients.Create(_pulse, options => options.CaptureContent = false));

        await PulseSdk.SpanAsync("draft", PulseSpanKind.Llm, span =>
        {
            span.SetInput("secret prompt");
            span.SetOutput("secret answer");
            span.SetUsage(10, 2);
            return Task.CompletedTask;
        });

        await PulseSdk.FlushAsync();
        var sent = _pulse.Spans.Single();
        sent.ContainsKey("input").ShouldBeFalse();
        sent.ContainsKey("output").ShouldBeFalse();
        sent["inputTokens"]!.GetValue<long>().ShouldBe(10);
    }

    [Fact]
    public async Task Until_configured_spans_cost_nothing_and_send_nothing()
    {
        PulseSdk.Replace(new PulseClient(Config.Disabled));

        var ran = await PulseSdk.TraceAsync("local", trace =>
        {
            trace.IsRecording.ShouldBeFalse();
            return Task.FromResult(true);
        });

        ran.ShouldBeTrue();
        (await PulseSdk.FlushAsync()).ShouldBeTrue();
        _pulse.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_span_longer_than_a_day_is_cut_to_one_and_an_old_one_is_dropped()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 16, 9, 0, 0, TimeSpan.Zero));
        var client = TestClients.Create(_pulse, time: time);

        // The old span first: nothing is queued yet, so moving time fires no flush timer.
        var old = client.Tracer.Start("stale", PulseSpanKind.Chain, null);
        time.Advance(TimeSpan.FromDays(8));
        client.Tracer.Finish(old);
        var day = client.Tracer.Start("batch", PulseSpanKind.Chain, null);
        time.Advance(TimeSpan.FromHours(25));
        client.Tracer.Finish(day);

        await client.FlushAsync(TimeSpan.FromSeconds(5));
        var sent = _pulse.Spans.Single();
        sent["startedAt"]!.GetValue<string>().ShouldBe("2026-12-24T09:00:00.000000Z");
        sent["endedAt"]!.GetValue<string>().ShouldBe("2026-12-25T09:00:00.000000Z");
        _logger.Warnings.ShouldContain(warning => warning.Contains("more than 7 days ago", StringComparison.Ordinal));
        await client.ShutdownAsync();
    }

    [Fact]
    public void Init_says_when_nothing_will_be_sent()
    {
        PulseSdk.Init(new PulseOptions { ApiKey = "pk abc", Logger = _logger, HttpHandler = _pulse });
        PulseSdk.Init(new PulseOptions { ApiKey = "", Logger = _logger, Enabled = true, HttpHandler = _pulse });

        _logger.Warnings.ShouldContain(warning => warning.Contains("spaces or invisible characters", StringComparison.Ordinal));
        _logger.Warnings.ShouldNotContain(warning => warning.Contains("pk abc", StringComparison.Ordinal));
        PulseSdk.Version.ShouldBe("0.1.0");
    }

    [Fact]
    public void An_unknown_kind_is_refused()
    {
        Should.Throw<ArgumentOutOfRangeException>(() => PulseSdk.StartSpan("odd", (PulseSpanKind)42));
    }

    [Fact]
    public async Task Text_attributes_errors_and_names_are_cleaned_for_the_api()
    {
        await PulseSdk.SpanAsync(new string('n', 300), span =>
        {
            span.SetAttribute("note", new string('x', 2000));
            span.SetAttribute("ratio", 0.5);
            span.SetAttribute("ok", true);
            span.SetAttribute("missing", (string?)null);
            span.RecordError(new string('e', 5000));
            span.Name = "renamed\nspan";
            return Task.CompletedTask;
        });

        await PulseSdk.FlushAsync();
        var sent = _pulse.Spans.Single();
        sent["name"]!.GetValue<string>().ShouldBe("renamed span");
        sent["errorMessage"]!.GetValue<string>().Length.ShouldBe(4096);
        var attributes = sent["attributes"]!.AsObject();
        attributes["note"]!.GetValue<string>().Length.ShouldBe(1024);
        attributes["ratio"]!.GetValue<double>().ShouldBe(0.5);
        attributes["ok"]!.GetValue<bool>().ShouldBeTrue();
        attributes.ContainsKey("missing").ShouldBeTrue();
        attributes["missing"].ShouldBeNull();
        JsonNode.Parse(_pulse.Requests.Single().Json).ShouldNotBeNull();
    }
}
