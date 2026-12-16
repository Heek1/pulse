namespace Pulse.Llm.Tests;

public sealed class ConfigTests
{
    private static Func<string, string?> Env(params (string Name, string Value)[] values) =>
        name => values.FirstOrDefault(value => value.Name == name).Value;

    [Fact]
    public void Defaults_send_nothing_without_a_key()
    {
        var config = Config.Resolve(null, Env());

        config.ApiKey.ShouldBeNull();
        config.SendableApiKey.ShouldBeNull();
        config.Endpoint.ShouldBe("http://localhost:8080");
        config.Enabled.ShouldBeTrue();
        config.SampleRate.ShouldBe(1);
        config.CaptureContent.ShouldBeTrue();
        config.SpansUrl.ShouldBe(new Uri("http://localhost:8080/v1/spans"));
        config.GuardUrl.ShouldBe(new Uri("http://localhost:8080/v1/guard"));
    }

    [Fact]
    public void Environment_variables_fill_what_the_options_leave_out()
    {
        var config = Config.Resolve(
            new PulseOptions { SampleRate = 0.5 },
            Env(("PULSE_API_KEY", " pk_abc "), ("PULSE_ENDPOINT", "https://pulse.example.com/"), ("PULSE_SAMPLE_RATE", "0.1"), ("PULSE_CAPTURE_CONTENT", "off"), ("PULSE_ENABLED", "YES")));

        config.ApiKey.ShouldBe("pk_abc");
        config.SampleRate.ShouldBe(0.5);
        config.CaptureContent.ShouldBeFalse();
        config.Enabled.ShouldBeTrue();
        config.SpansUrl.ShouldBe(new Uri("https://pulse.example.com/v1/spans"));
    }

    [Fact]
    public void A_disabled_sdk_sends_nothing_even_with_a_key()
    {
        Config.Resolve(new PulseOptions { ApiKey = "pk_abc", Enabled = false }, Env()).SendableApiKey.ShouldBeNull();
    }

    [Theory]
    [InlineData("\u001b[200~pk_abc\u001b[201~\n", "pk_abc")]
    [InlineData("﻿ pk_abc\r\n", "pk_abc")]
    [InlineData("   ", null)]
    public void Pasted_keys_are_cleaned(string pasted, string? expected)
    {
        Config.CleanApiKey(pasted).ShouldBe(expected);
    }

    [Fact]
    public void A_key_with_spaces_or_invisible_characters_is_never_sent()
    {
        Config.IsSendableApiKey("pk_abc").ShouldBeTrue();
        Config.IsSendableApiKey("pk abc").ShouldBeFalse();
        Config.IsSendableApiKey("pk_​abc").ShouldBeFalse();
        Config.Resolve(new PulseOptions { ApiKey = "pk abc" }, Env()).SendableApiKey.ShouldBeNull();
    }

    [Fact]
    public void Budget_guard_comes_from_options_or_PULSE_GUARD_and_PULSE_GUARD_ON_ERROR()
    {
        var defaults = Config.Resolve(null, Env());
        defaults.Guard.ShouldBeTrue();
        defaults.GuardOnError.ShouldBe(GuardFailureMode.Open);

        var environment = Config.Resolve(null, Env(("PULSE_GUARD", "false"), ("PULSE_GUARD_ON_ERROR", " Closed ")));
        environment.Guard.ShouldBeFalse();
        environment.GuardOnError.ShouldBe(GuardFailureMode.Closed);

        var options = Config.Resolve(
            new PulseOptions { Guard = true, GuardOnError = GuardFailureMode.Open },
            Env(("PULSE_GUARD", "0"), ("PULSE_GUARD_ON_ERROR", "closed")));
        options.Guard.ShouldBeTrue();
        options.GuardOnError.ShouldBe(GuardFailureMode.Open);

        Should.Throw<ArgumentException>(() => Config.Resolve(null, Env(("PULSE_GUARD_ON_ERROR", "shut"))));
        Should.Throw<ArgumentOutOfRangeException>(() => Config.Resolve(new PulseOptions { GuardOnError = (GuardFailureMode)7 }, Env()));
    }

    [Fact]
    public void Values_that_cannot_work_are_refused_at_start_up()
    {
        Should.Throw<ArgumentException>(() => Config.Resolve(new PulseOptions { Endpoint = "pulse.example.com" }, Env()));
        Should.Throw<ArgumentOutOfRangeException>(() => Config.Resolve(new PulseOptions { SampleRate = 1.5 }, Env()));
        Should.Throw<ArgumentOutOfRangeException>(() => Config.Resolve(null, Env(("PULSE_SAMPLE_RATE", "lots"))));
        Should.Throw<ArgumentOutOfRangeException>(() => Config.Resolve(new PulseOptions { MaxBatchSpans = 501 }, Env()));
        Should.Throw<ArgumentOutOfRangeException>(() => Config.Resolve(new PulseOptions { MaxBatchSpans = 10, MaxQueueSpans = 5 }, Env()));
        Should.Throw<ArgumentOutOfRangeException>(() => Config.Resolve(new PulseOptions { MaxRetries = -1 }, Env()));
        Should.Throw<ArgumentOutOfRangeException>(() => Config.Resolve(new PulseOptions { FlushInterval = TimeSpan.Zero }, Env()));
    }
}
