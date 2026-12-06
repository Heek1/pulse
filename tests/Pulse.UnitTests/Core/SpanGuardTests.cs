using Pulse.Core.Budgets;

namespace Pulse.UnitTests.Core;

public sealed class SpanGuardTests
{
    [Fact]
    public void ReadsWhatTheSdkRecorded()
    {
        SpanGuard.Read("downgrade", "exceeded", "day", "gpt-4.1").ShouldBe(new SpanGuard("downgrade", "exceeded", "day", "gpt-4.1"));
        SpanGuard.Read("warn", "exceeded", "month", null).ShouldBe(new SpanGuard("warn", "exceeded", "month", null));
        SpanGuard.Read("block", "unreachable", null, null).ShouldBe(new SpanGuard("block", "unreachable", null, null));
    }

    [Fact]
    public void ASpanTheGuardDidNotTouch_HasNoMark()
    {
        SpanGuard.Read(null, null, null, null).ShouldBeNull();
        SpanGuard.Read("Downgrade", "exceeded", "day", "gpt-4.1").ShouldBeNull();
        SpanGuard.Read("throttle", "exceeded", "day", null).ShouldBeNull();
        SpanGuard.Read("", null, null, null).ShouldBeNull();
    }

    [Fact]
    public void KeepsOnlyTheSdksValues()
    {
        SpanGuard.Read("warn", "because", "week", "gpt-4.1").ShouldBe(new SpanGuard("warn", null, null, null));
        SpanGuard.Read("downgrade", "exceeded", "day", "gpt 4.1").ShouldBe(new SpanGuard("downgrade", "exceeded", "day", null));
        SpanGuard.Read("downgrade", "exceeded", "day", new string('m', 129)).ShouldBe(new SpanGuard("downgrade", "exceeded", "day", null));
        SpanGuard.Read("downgrade", "exceeded", "day", "gpt‑4.1").ShouldBe(new SpanGuard("downgrade", "exceeded", "day", null)); // a non-breaking hyphen
    }
}
