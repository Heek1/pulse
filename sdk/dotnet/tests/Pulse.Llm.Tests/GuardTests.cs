using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Time.Testing;

namespace Pulse.Llm.Tests;

[Collection(nameof(SdkState))]
public sealed class GuardTests : IDisposable
{
    private static readonly Uri Url = new("https://pulse.example.com/v1/guard");

    private readonly FakePulse _pulse = new();
    private readonly FakeTimeProvider _time = new();
    private readonly ListLogger _logger = new();
    private readonly List<Guard> _guards = [];

    public GuardTests() => Log.Use(_logger);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        foreach (var guard in _guards)
        {
            guard.Dispose();
        }

        Log.Use(null);
        _pulse.Dispose();
    }

    /// <summary>A used-up daily budget with <paramref name="policy"/>, as the API sends it, with <paramref name="changes"/> applied.</summary>
    internal static string Exceeded(string policy, params (string Name, JsonNode? Value)[] changes)
    {
        var state = new JsonObject
        {
            ["active"] = true,
            ["state"] = "exceeded",
            ["period"] = "day",
            ["policy"] = policy,
            ["spentUsd"] = 25.37m,
            ["limitUsd"] = 25,
            ["downgrades"] = JsonNode.Parse("""
                [{"provider":"openai","from":"gpt-4.1","to":"gpt-4.1-mini"},
                 {"provider":"anthropic","from":"claude-sonnet-4-5","to":"claude-haiku-4-5"},
                 {"provider":"google","from":"gemini-2.5-pro","to":"gemini-2.5-flash"}]
                """),
            ["evaluatedAt"] = "2026-12-11T12:00:30+00:00",
            ["refreshSeconds"] = 30,
        };
        foreach (var (name, value) in changes)
        {
            state[name] = value;
        }

        return state.ToJsonString();
    }

    // -- the state -------------------------------------------------------------------------------

    [Fact]
    public void The_state_is_read_leniently_unknown_fields_are_ignored_and_odd_values_fall_back()
    {
        var body = Exceeded(
            "downgrade",
            ("downgrades", JsonNode.Parse("""[{"provider":"openai","from":"gpt-4.1","to":"gpt-4.1-mini"},{"provider":"openai","from":4},"gpt-5",null]""")),
            ("surprise", new JsonObject { ["nested"] = true }),
            ("refreshSeconds", 1));

        var state = GuardState.Parse(Encoding.UTF8.GetBytes(body)).ShouldNotBeNull();

        state.Active.ShouldBeTrue();
        state.State.ShouldBe("exceeded");
        state.Period.ShouldBe("day");
        state.Policy.ShouldBe("downgrade");
        state.SpentUsd.ShouldBe(25.37m);
        state.LimitUsd.ShouldBe(25m);
        state.Downgrades.ShouldBe([new Downgrade("openai", "gpt-4.1", "gpt-4.1-mini")]);
        state.RefreshSeconds.ShouldBe(5);

        var inactive = GuardState.Parse("""{"active":false,"refreshSeconds":9999}"""u8).ShouldNotBeNull();
        inactive.State.ShouldBe("ok");
        inactive.RefreshSeconds.ShouldBe(300);
        var odd = GuardState.Parse("""{"active":true,"refreshSeconds":"soon","spentUsd":"1"}"""u8).ShouldNotBeNull();
        odd.RefreshSeconds.ShouldBe(30);
        odd.SpentUsd.ShouldBeNull();
        foreach (var refused in new[] { "not json", "[]", "null", """{"active":"yes"}""", "{}", "" })
        {
            GuardState.Parse(Encoding.UTF8.GetBytes(refused)).ShouldBeNull(refused);
        }
    }

    [Fact]
    public async Task The_state_is_requested_with_the_project_key_from_the_guard_url()
    {
        var guard = Create();

        (await guard.RefreshAsync(Token)).ShouldBeTrue();

        var request = _pulse.GuardRequests.Single();
        request.Method.ShouldBe(HttpMethod.Get);
        request.Uri.ShouldBe(Url);
        request.Headers.ShouldContain("Authorization: Bearer pk_test");
        request.Headers.ShouldContain("Accept: application/json");
        request.Headers.ShouldContain($"User-Agent: pulse-llm-dotnet/{PulseSdk.Version}");
        guard.State.ShouldNotBeNull().Active.ShouldBeFalse();
        _pulse.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_body_larger_than_64_KiB_is_not_trusted_whether_or_not_its_length_is_known()
    {
        var padded = Exceeded("block", ("padding", new string('x', 70_000)));
        _pulse.Guard = index => index == 0
            ? FakePulse.GuardAnswer(padded)
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new Unsized(Encoding.UTF8.GetBytes(padded))) };
        var guard = Create();

        (await guard.RefreshAsync(Token)).ShouldBeFalse();
        (await guard.RefreshAsync(Token)).ShouldBeFalse();

        guard.State.ShouldBeNull();
    }

    [Fact]
    public async Task A_refused_key_is_reported_once()
    {
        _pulse.Guard = _ => FakePulse.GuardAnswer("", HttpStatusCode.Unauthorized);
        var guard = Create();

        await guard.RefreshAsync(Token);
        await guard.RefreshAsync(Token);

        _logger.Warnings.ShouldBe(["pulse: Pulse refused the API key when reading the budget guard state (HTTP 401)"]);
    }

    [Fact]
    public async Task A_server_that_does_not_answer_is_given_up_after_the_timeout()
    {
        using var silent = new Silent();
        var guard = Create(timeout: TimeSpan.FromMilliseconds(100), handler: silent);
        var clock = Stopwatch.StartNew();

        (await guard.RefreshAsync(Token)).ShouldBeFalse();

        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(2));
    }

    // -- decisions -------------------------------------------------------------------------------

    [Fact]
    public async Task Nothing_is_applied_before_the_first_answer_or_while_the_budget_holds()
    {
        _pulse.Guard = _ => FakePulse.GuardAnswer("""{"active":true,"state":"nearing","policy":"block","period":"month"}""");
        var guard = Create();

        guard.Decide("openai", "gpt-4.1").ShouldBeNull();
        guard.Acting.ShouldBeFalse();
        await guard.RefreshAsync(Token);

        guard.Decide("openai", "gpt-4.1").ShouldBeNull();
        guard.Acting.ShouldBeFalse();
    }

    [Fact]
    public async Task A_block_gives_a_clear_exception_the_application_can_catch()
    {
        _pulse.Guard = _ => FakePulse.GuardAnswer(Exceeded("block"));
        var guard = Create();
        await guard.RefreshAsync(Token);

        guard.Acting.ShouldBeTrue();
        var decision = guard.Decide("openai", "gpt-4.1").ShouldNotBeNull();
        decision.Action.ShouldBe("block");
        decision.Reason.ShouldBe("exceeded");
        decision.Period.ShouldBe("day");
        var error = decision.Error.ShouldNotBeNull();
        error.Message.ShouldBe("Pulse Budget Guard: the daily budget of $25.00 is used up ($25.37 spent), so openai/gpt-4.1 was not called.");
        error.Provider.ShouldBe("openai");
        error.Model.ShouldBe("gpt-4.1");
        error.Period.ShouldBe("day");
        error.SpentUsd.ShouldBe(25.37m);
        error.LimitUsd.ShouldBe(25m);
        error.Unreachable.ShouldBeFalse();

        _pulse.Guard = _ => FakePulse.GuardAnswer(Exceeded("block", ("period", "month"), ("spentUsd", 1520.5m), ("limitUsd", 1500)));
        await guard.RefreshAsync(Token);
        guard.Decide("anthropic", null).ShouldNotBeNull().Error.ShouldNotBeNull().Message.ShouldBe(
            "Pulse Budget Guard: the monthly budget of $1,500.00 is used up ($1,520.50 spent), so anthropic was not called.");
        _logger.Warnings.ShouldBeEmpty();
    }

    [Fact]
    public void The_exception_also_has_the_standard_constructors()
    {
        new BudgetExceededException().Message.ShouldBe("Pulse Budget Guard: the budget is used up.");
        var cause = new InvalidOperationException("cause");
        var error = new BudgetExceededException("over budget", cause);
        error.InnerException.ShouldBeSameAs(cause);
        error.Provider.ShouldBe("");
        error.Model.ShouldBeNull();
        error.Unreachable.ShouldBeFalse();
    }

    [Theory]
    [InlineData("openai", "gpt-4.1", "gpt-4.1-mini")]
    [InlineData("openai", "gpt-4.1-2025-04-14", "gpt-4.1-mini")]
    [InlineData("anthropic", "claude-sonnet-4-5-20250929", "claude-haiku-4-5")]
    [InlineData("google", "gemini-2.5-pro", "gemini-2.5-flash")]
    [InlineData("google", "models/gemini-2.5-pro", "models/gemini-2.5-flash")]
    public async Task A_downgrade_goes_to_the_paired_cheaper_model(string provider, string model, string cheaper)
    {
        _pulse.Guard = _ => FakePulse.GuardAnswer(Exceeded("downgrade"));
        var guard = Create();
        await guard.RefreshAsync(Token);

        guard.Decide(provider, model).ShouldBe(new GuardDecision("downgrade", "exceeded", "day") { Model = cheaper, RequestedModel = model });

        _logger.Warnings.ShouldBe([$"pulse: the daily budget of $25.00 is used up; calling {provider}/{cheaper} instead of {model}"]);
    }

    [Theory]
    [InlineData("openai", "gpt-5")]
    [InlineData("groq", "gpt-4.1")]
    [InlineData("openai", null)]
    public async Task A_model_without_a_pair_is_only_warned_about(string provider, string? model)
    {
        _pulse.Guard = _ => FakePulse.GuardAnswer(Exceeded("downgrade"));
        var guard = Create();
        await guard.RefreshAsync(Token);

        guard.Decide(provider, model).ShouldBe(new GuardDecision("warn", "exceeded", "day"));

        _logger.Warnings.ShouldBe(["pulse: the daily budget of $25.00 is used up; calls continue"]);
    }

    [Fact]
    public async Task The_same_warning_is_logged_at_most_once_a_minute()
    {
        _pulse.Guard = _ => FakePulse.GuardAnswer(Exceeded("warn", ("refreshSeconds", 300)));
        var guard = Create();
        await guard.RefreshAsync(Token);

        for (var call = 0; call < 5; call++)
        {
            guard.Decide("openai", "gpt-4.1").ShouldNotBeNull().Action.ShouldBe("warn");
        }

        _logger.Warnings.Count.ShouldBe(1);
        _time.Advance(TimeSpan.FromSeconds(59));
        guard.Decide("openai", "gpt-4.1");
        _logger.Warnings.Count.ShouldBe(1);
        _time.Advance(TimeSpan.FromSeconds(2));
        guard.Decide("openai", "gpt-4.1");
        _logger.Warnings.Count.ShouldBe(2);
    }

    // -- when Pulse cannot be reached ------------------------------------------------------------

    [Fact]
    public async Task By_default_it_fails_open_even_once_the_last_answer_is_out_of_date()
    {
        _pulse.Guard = _ => throw new HttpRequestException("connection refused");
        var never = Create();
        (await never.RefreshAsync(Token)).ShouldBeFalse();
        never.Decide("openai", "gpt-4.1").ShouldBeNull();

        _pulse.Guard = index => index == 1 ? FakePulse.GuardAnswer(Exceeded("block")) : throw new HttpRequestException("connection refused");
        var later = Create();
        await later.RefreshAsync(Token);
        later.Decide("openai", "gpt-4.1").ShouldNotBeNull().Action.ShouldBe("block");
        _time.Advance(TimeSpan.FromSeconds(91)); // three refresh intervals and a second
        await later.RefreshAsync(Token);
        later.Decide("openai", "gpt-4.1").ShouldBeNull();
    }

    [Fact]
    public async Task With_GuardOnError_Closed_an_unreachable_Pulse_counts_as_a_used_up_budget()
    {
        _pulse.Guard = _ => FakePulse.GuardAnswer("", HttpStatusCode.ServiceUnavailable);
        var never = Create(GuardFailureMode.Closed);
        never.Decide("openai", "gpt-4.1").ShouldBeNull(); // not asked yet
        await never.RefreshAsync(Token);

        var blocked = never.Decide("openai", "gpt-4.1").ShouldNotBeNull();
        blocked.Action.ShouldBe("block");
        blocked.Reason.ShouldBe("unreachable");
        blocked.Period.ShouldBeNull();
        var error = blocked.Error.ShouldNotBeNull();
        error.Message.ShouldBe("Pulse Budget Guard: Pulse could not be reached and GuardOnError is Closed, so openai/gpt-4.1 was not called.");
        error.Unreachable.ShouldBeTrue();

        _pulse.Guard = index => index == 1 ? FakePulse.GuardAnswer(Exceeded("downgrade", ("state", "ok"))) : throw new TaskCanceledException("timeout");
        var seen = Create(GuardFailureMode.Closed);
        await seen.RefreshAsync(Token);
        seen.Decide("openai", "gpt-4.1").ShouldBeNull(); // within budget
        _time.Advance(TimeSpan.FromSeconds(91));
        await seen.RefreshAsync(Token);

        seen.Decide("openai", "gpt-4.1").ShouldBe(new GuardDecision("downgrade", "unreachable", null) { Model = "gpt-4.1-mini", RequestedModel = "gpt-4.1" });
        _logger.Warnings.ShouldBe(["pulse: Pulse cannot be reached and GuardOnError is Closed; calling openai/gpt-4.1-mini instead of gpt-4.1"]);
    }

    // -- in the background -----------------------------------------------------------------------

    [Fact]
    public async Task It_refreshes_in_the_background_from_the_start_and_stops()
    {
        _pulse.Guard = _ => FakePulse.GuardAnswer(Exceeded("warn"));
        var guard = new Guard(new GuardOptions(Url, "pk_test", GuardFailureMode.Open, TimeSpan.FromSeconds(1)), _pulse);
        _guards.Add(guard);

        guard.Start();
        guard.Start();
        await Eventually.Until(() => guard.State is not null);

        _pulse.GuardRequests.Count.ShouldBe(1);
        guard.Dispose();
        guard.Start();
        (await guard.RefreshAsync(Token)).ShouldBeFalse();
        _pulse.GuardRequests.Count.ShouldBe(1);
    }

    [Fact]
    public async Task A_client_has_a_guard_only_when_it_sends_and_the_guard_is_on()
    {
        PulseClient Client(PulseOptions options)
        {
            options.HttpHandler = _pulse;
            return new PulseClient(Config.Resolve(options, _ => null));
        }

        var on = Client(new PulseOptions { ApiKey = "pk_test" });
        var guard = on.Guard.ShouldNotBeNull();
        Client(new PulseOptions()).Guard.ShouldBeNull();
        Client(new PulseOptions { ApiKey = "pk_test", Guard = false }).Guard.ShouldBeNull();
        Client(new PulseOptions { ApiKey = "pk_test", Enabled = false }).Guard.ShouldBeNull();

        await Eventually.Until(() => guard.State is not null);
        _pulse.GuardRequests.Single().Uri.ShouldBe(new Uri("http://localhost:8080/v1/guard"));
        await on.ShutdownAsync(TimeSpan.FromSeconds(1));
        (await guard.RefreshAsync(Token)).ShouldBeFalse();
    }

    private Guard Create(GuardFailureMode onError = GuardFailureMode.Open, TimeSpan? timeout = null, HttpMessageHandler? handler = null)
    {
        var guard = new Guard(new GuardOptions(Url, "pk_test", onError, timeout ?? TimeSpan.FromSeconds(1)), handler ?? _pulse, _time);
        _guards.Add(guard);
        return guard;
    }

    /// <summary>A body whose length is not known up front, as with chunked transfer encoding.</summary>
    private sealed class Unsized(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
    }

    /// <summary>A Pulse that never answers.</summary>
    private sealed class Silent : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new UnreachableException();
        }
    }
}
