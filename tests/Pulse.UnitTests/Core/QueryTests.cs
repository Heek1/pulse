using System.Buffers.Binary;
using System.Buffers.Text;
using Pulse.Core.Query;
using Pulse.Data.Query;

namespace Pulse.UnitTests.Core;

public sealed class TraceCursorTests
{
    private static readonly Guid Trace = Guid.Parse("4bf92f35-77b3-4da6-a3ce-929d0e0e4736");

    [Fact]
    public void Cursor_RoundTripsToTheMicrosecond()
    {
        var cursor = new TraceCursor(new DateTimeOffset(2026, 12, 2, 11, 59, 50, TimeSpan.Zero).AddTicks(1_234_560), Trace);

        var encoded = cursor.Encode();

        encoded.Length.ShouldBe(32);
        encoded.ShouldNotContain("=");
        TraceCursor.TryDecode(encoded, out var decoded).ShouldBeTrue();
        decoded.ShouldBe(cursor);
    }

    [Fact]
    public void Cursor_IsTheSameForTheSameInstantInAnyOffset()
    {
        var utc = new TraceCursor(new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero), Trace);
        var kyiv = new TraceCursor(new DateTimeOffset(2026, 12, 2, 14, 0, 0, TimeSpan.FromHours(2)), Trace);

        kyiv.Encode().ShouldBe(utc.Encode());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not a cursor")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")] // 31 characters
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")] // 33 characters
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAA!!")] // not base64url
    [InlineData("_____________AAAAAAAAAAAAAAAAAAA")] // a negative timestamp
    public void Cursor_RejectsAnythingElse(string? value) => TraceCursor.TryDecode(value, out _).ShouldBeFalse();

    [Fact]
    public void Cursor_RejectsTimesBeyondYear9999()
    {
        Span<byte> bytes = stackalloc byte[24];
        BinaryPrimitives.WriteInt64BigEndian(bytes, long.MaxValue);

        TraceCursor.TryDecode(Base64Url.EncodeToString(bytes), out _).ShouldBeFalse();
    }
}

public sealed class TimeWindowTests
{
    [Fact]
    public void StorageDays_ReachOneDayBackAndTwoDaysForward()
    {
        var window = new TimeWindow(
            new DateTimeOffset(2026, 12, 2, 0, 30, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 12, 3, 23, 0, 0, TimeSpan.Zero));

        window.StorageDays.ShouldBe(new StorageDays(new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 5)));
    }

    [Fact]
    public void StorageDays_UseUtcDays()
    {
        // 01:00 in Kyiv on 3 December is still 2 December in UTC.
        var window = new TimeWindow(
            new DateTimeOffset(2026, 12, 3, 1, 0, 0, TimeSpan.FromHours(2)),
            new DateTimeOffset(2026, 12, 3, 1, 30, 0, TimeSpan.FromHours(2)));

        window.From.Offset.ShouldBe(TimeSpan.Zero);
        window.StorageDays.First.ShouldBe(new DateOnly(2026, 12, 1));
    }

    [Fact]
    public void Window_MustBeOrderedAndAtMost92DaysLong()
    {
        var start = new DateTimeOffset(2026, 12, 2, 0, 0, 0, TimeSpan.Zero);

        Should.Throw<ArgumentException>(() => new TimeWindow(start, start));
        Should.Throw<ArgumentException>(() => new TimeWindow(start, start.AddDays(-1)));
        Should.Throw<ArgumentException>(() => new TimeWindow(start, start.AddDays(92).AddTicks(1)));
        new TimeWindow(start, start.AddDays(92)).Length.ShouldBe(TimeSpan.FromDays(92));
    }
}

public sealed class MetricsIntervalTests
{
    private static readonly DateTimeOffset End = new(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(1, "1m")]
    [InlineData(3, "1m")]
    [InlineData(4, "5m")]
    [InlineData(24, "15m")]
    [InlineData(24 * 7, "1h")]
    [InlineData(24 * 30, "6h")]
    [InlineData(24 * 90, "1d")]
    public void Automatic_IsTheFinestWithAtMost200Points(int hours, string expected)
    {
        var window = new TimeWindow(End.AddHours(-hours), End);

        var interval = MetricsInterval.For(window);

        interval.Name.ShouldBe(expected);
        interval.Points(window).ShouldBeLessThanOrEqualTo(MetricsInterval.TargetPoints);
    }

    [Fact]
    public void Parse_KnowsOnlyTheListedNames()
    {
        MetricsInterval.TryParse("15m", out var interval).ShouldBeTrue();
        interval.Step.ShouldBe(TimeSpan.FromMinutes(15));
        MetricsInterval.TryParse("2m", out _).ShouldBeFalse();
        MetricsInterval.TryParse("1H", out _).ShouldBeFalse();
        MetricsInterval.TryParse(null, out _).ShouldBeFalse();
    }

    [Fact]
    public void Points_CountPartialBuckets()
    {
        MetricsInterval.TryParse("1h", out var hourly).ShouldBeTrue();

        hourly.Points(new TimeWindow(End.AddMinutes(-61), End)).ShouldBe(2);
    }
}

public sealed class SpanTreeTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Spans_AreDepthFirstWithSiblingsByStartTime()
    {
        //  1 agent
        //  ├─ 3 llm       (t+0.5)
        //  └─ 2 retrieval (t+1)
        //     └─ 4 embed  (t+2)
        var spans = new[] { S(4, 2, 2), S(2, 1, 1), S(1, null, 0), S(3, 1, 0.5) };

        Order(spans).ShouldBe([(1, 0), (3, 1), (2, 1), (4, 2)]);
    }

    [Fact]
    public void Siblings_StartingTogether_AreOrderedById()
    {
        Order([S(1, null, 0), S(9, 1, 1), S(5, 1, 1)]).ShouldBe([(1, 0), (5, 1), (9, 1)]);
    }

    [Fact]
    public void Spans_WithAMissingParent_BecomeRoots()
    {
        // 7's parent never arrived; 8 names itself as its parent.
        Order([S(1, null, 0), S(7, 99, 1), S(8, 8, 2), S(2, 1, 3)]).ShouldBe([(1, 0), (2, 1), (7, 0), (8, 0)]);
    }

    [Fact]
    public void Cycles_AreListedOnce_FromTheirEarliestSpan()
    {
        // 5 → 6 → 5: neither is a root, both must still appear exactly once.
        Order([S(1, null, 0), S(6, 5, 2), S(5, 6, 1)]).ShouldBe([(1, 0), (5, 0), (6, 1)]);
    }

    [Fact]
    public void DeepChains_DoNotOverflowTheStack()
    {
        var spans = Enumerable.Range(1, 50_000).Select(i => S(i, i == 1 ? null : i - 1, i)).ToList();

        var ordered = Order(spans);

        ordered.Count.ShouldBe(50_000);
        ordered[^1].ShouldBe((50_000, 49_999));
    }

    [Fact]
    public void DuplicateIds_AreListedOnce()
    {
        Order([S(1, null, 0), S(1, null, 5)]).ShouldBe([(1, 0)]);
    }

    private static (long Id, long? Parent, DateTimeOffset Start) S(long id, long? parent, double seconds) =>
        (id, parent, T0.AddSeconds(seconds));

    private static List<(long Id, int Depth)> Order(IReadOnlyList<(long Id, long? Parent, DateTimeOffset Start)> spans) =>
        [.. SpanTree.Order(spans, s => s.Id, s => s.Parent, s => s.Start).Select(p => (p.Span.Id, p.Depth))];
}

public sealed class LikePatternTests
{
    [Theory]
    [InlineData("checkout", "checkout")]
    [InlineData("50%", @"50\%")]
    [InlineData("a_b", @"a\_b")]
    [InlineData(@"c:\temp", @"c:\\temp")]
    public void EscapeLike_MakesWildcardsLiteral(string value, string expected) =>
        TraceReader.EscapeLike(value).ShouldBe(expected);
}
