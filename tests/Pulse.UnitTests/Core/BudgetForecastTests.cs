using Pulse.Core.Budgets;

namespace Pulse.UnitTests.Core;

public sealed class BudgetForecastTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 15, 30, 0, TimeSpan.Zero);

    /// <summary>A week of working days costing 5 or 15 dollars an hour, and one at 10: the mean is 10 an hour.</summary>
    private static readonly decimal[] UnevenWeek = [5m, 15m, 5m, 15m, 5m, 15m, 10m];

    /// <summary>A day that costs <paramref name="perHour"/> in every hour from 09:00 to 17:59 and nothing otherwise.</summary>
    private static decimal[] WorkingDay(decimal perHour) =>
        Enumerable.Range(0, 24).Select(h => h is >= 9 and < 18 ? perHour : 0m).ToArray();

    [Fact]
    public void Bounds_AreUtcDaysAndMonths()
    {
        var local = new DateTimeOffset(2026, 12, 1, 1, 0, 0, TimeSpan.FromHours(2)); // 23:00 on 30 November in UTC

        BudgetForecast.Bounds(BudgetPeriod.Day, local).ShouldBe((
            new DateTimeOffset(2026, 11, 30, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero)));
        BudgetForecast.Bounds(BudgetPeriod.Month, local).ShouldBe((
            new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero)));
    }

    [Fact]
    public void Day_ExpectsEachRemainingHourToCostWhatItUsuallyDoes()
    {
        var history = Enumerable.Range(0, 7).Select(_ => (IReadOnlyList<decimal>)WorkingDay(10m)).ToList();

        var day = BudgetForecast.ForDay(Now, 60m, history);

        // Half of 15:00 and all of 16:00 and 17:00 are left of the working day: 25 more dollars, with no spread.
        day.MidUsd.ShouldBe(85m);
        day.LowUsd.ShouldBe(85m);
        day.HighUsd.ShouldBe(85m);
        day.Start.ShouldBe(new DateTimeOffset(2026, 12, 6, 0, 0, 0, TimeSpan.Zero));
        day.Cone[0].ShouldBe(new ConePoint(Now, 60m, 60m, 60m));
        day.Cone.Select(p => p.At.Hour).Skip(1).ShouldBe(Enumerable.Range(16, 9).Select(h => h % 24));
        day.Cone[^1].At.ShouldBe(day.End);
    }

    [Fact]
    public void Day_WidensWithTheSpreadOfPastDays_AndNeverDropsBelowWhatIsSpent()
    {
        var history = UnevenWeek.Select(c => (IReadOnlyList<decimal>)WorkingDay(c)).ToList();

        var day = BudgetForecast.ForDay(new DateTimeOffset(2026, 12, 6, 9, 0, 0, TimeSpan.Zero), 0m, history);

        day.MidUsd.ShouldBe(90m);
        day.HighUsd.ShouldBeGreaterThan(day.MidUsd);
        day.LowUsd.ShouldBeLessThan(day.MidUsd);
        day.LowUsd.ShouldBeGreaterThanOrEqualTo(0m);
        (day.HighUsd - day.MidUsd).ShouldBe(day.MidUsd - day.LowUsd, 0.0002m);
        for (var i = 1; i < day.Cone.Count; i++)
        {
            day.Cone[i].MidUsd.ShouldBeGreaterThanOrEqualTo(day.Cone[i - 1].MidUsd);
            day.Cone[i].HighUsd.ShouldBeGreaterThanOrEqualTo(day.Cone[i - 1].HighUsd);
        }
    }

    [Fact]
    public void Day_ReadsOnlyTheLastSevenDays()
    {
        var history = new List<IReadOnlyList<decimal>> { WorkingDay(1000m) };
        history.AddRange(Enumerable.Range(0, 7).Select(_ => (IReadOnlyList<decimal>)WorkingDay(10m)));

        BudgetForecast.ForDay(Now, 60m, history).MidUsd.ShouldBe(85m);
    }

    [Fact]
    public void Day_RejectsADayWithoutTwentyFourHours()
    {
        Should.Throw<ArgumentException>(() => BudgetForecast.ForDay(Now, 0m, [new decimal[23]]));
    }

    [Fact]
    public void Month_SpreadsTheRecentDailyMeanOverTheDaysLeft()
    {
        var month = BudgetForecast.ForMonth(Now, 120m, Enumerable.Repeat(20m, 14).ToList());

        // 25.35 days are left of December: from 15:30 on the 6th to midnight on 1 January.
        month.MidUsd.ShouldBe(120m + (20m * 25.354166666666666666666666667m), 0.001m);
        month.LowUsd.ShouldBe(month.MidUsd);
        month.End.ShouldBe(new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero));
        month.Cone.Count.ShouldBe(27); // now, then midnight of the 7th to the 1st
        month.Cone[1].At.ShouldBe(new DateTimeOffset(2026, 12, 7, 0, 0, 0, TimeSpan.Zero));
    }

    [Fact]
    public void Month_ConeGrowsWithTheSquareRootOfTheTimeLeft()
    {
        var history = Enumerable.Range(0, 14).Select(i => i % 2 == 0 ? 10m : 30m).ToList();

        var month = BudgetForecast.ForMonth(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero), 0m, history);

        var afterFourDays = month.Cone[4];
        var afterSixteenDays = month.Cone[16];
        var halfWidth = (afterFourDays.HighUsd - afterFourDays.MidUsd) * 2; // √16 = 2 × √4
        (afterSixteenDays.HighUsd - afterSixteenDays.MidUsd).ShouldBe(halfWidth, 0.001m);
    }

    [Fact]
    public void WithoutHistory_TheForecastIsWhatIsSpent()
    {
        var day = BudgetForecast.ForDay(Now, 3m, []);
        var month = BudgetForecast.ForMonth(Now, 7m, []);

        (day.LowUsd, day.MidUsd, day.HighUsd).ShouldBe((3m, 3m, 3m));
        (month.LowUsd, month.MidUsd, month.HighUsd).ShouldBe((7m, 7m, 7m));
    }

    [Theory]
    [InlineData(50, 70, null, BudgetState.Ok)]
    [InlineData(50, 70, 100, BudgetState.Ok)]
    [InlineData(80, 90, 100, BudgetState.Nearing)]
    [InlineData(10, 101, 100, BudgetState.Nearing)]
    [InlineData(100, 100, 100, BudgetState.Exceeded)]
    [InlineData(130, 200, 100, BudgetState.Exceeded)]
    public void State_FollowsSpendAndForecast(int spent, int expected, int? limit, BudgetState state)
    {
        BudgetForecast.StateOf(spent, expected, limit).ShouldBe(state);
    }

    [Fact]
    public void Worst_PicksTheWorsePeriod_AndTheMonthOnATie()
    {
        BudgetForecast.Worst(BudgetState.Ok, BudgetState.Ok).ShouldBe((BudgetState.Ok, (BudgetPeriod?)null));
        BudgetForecast.Worst(BudgetState.Exceeded, BudgetState.Nearing).ShouldBe((BudgetState.Exceeded, BudgetPeriod.Day));
        BudgetForecast.Worst(BudgetState.Ok, BudgetState.Nearing).ShouldBe((BudgetState.Nearing, BudgetPeriod.Month));
        BudgetForecast.Worst(BudgetState.Exceeded, BudgetState.Exceeded).ShouldBe((BudgetState.Exceeded, BudgetPeriod.Month));
    }

    [Theory]
    [InlineData("0.01", true)]
    [InlineData("1000000", true)]
    [InlineData("250.50", true)]
    [InlineData("0", false)]
    [InlineData("0.005", false)]
    [InlineData("1000000.01", false)]
    [InlineData("-5", false)]
    public void Limits_AreWholeCentsWithinRange(string usd, bool valid)
    {
        BudgetRules.IsValidLimit(decimal.Parse(usd, System.Globalization.CultureInfo.InvariantCulture)).ShouldBe(valid);
    }

    [Fact]
    public void Policies_RoundTripTheirNames()
    {
        foreach (var policy in Enum.GetValues<BudgetPolicy>())
        {
            BudgetRules.TryParsePolicy(BudgetRules.Name(policy), out var parsed).ShouldBeTrue();
            parsed.ShouldBe(policy);
        }

        BudgetRules.TryParsePolicy("Block", out _).ShouldBeFalse();
        BudgetRules.TryParsePolicy(null, out _).ShouldBeFalse();
    }

    [Fact]
    public void Downgrades_NameAProviderAndTwoDifferentModels_EachModelOnce()
    {
        BudgetRules.DowngradeProblem([new("openai", "gpt-4.1", "gpt-4.1-mini"), new("anthropic", "claude-sonnet-5-5", "claude-haiku-5-5")]).ShouldBeNull();

        BudgetRules.DowngradeProblem([new("OpenAI", "gpt-4.1", "gpt-4.1-mini")]).ShouldNotBeNull();
        BudgetRules.DowngradeProblem([new("openai", "gpt-4.1", "gpt-4.1")]).ShouldNotBeNull();
        BudgetRules.DowngradeProblem([new("openai", " gpt-4.1", "gpt-4.1-mini")]).ShouldNotBeNull();
        BudgetRules.DowngradeProblem([new("openai", "gpt-4.1", "")]).ShouldNotBeNull();
        BudgetRules.DowngradeProblem([new("openai", "gpt-4.1", "gpt-4.1-mini"), new("openai", "gpt-4.1", "gpt-4.1-nano")]).ShouldNotBeNull();
        BudgetRules.DowngradeProblem(Enumerable.Range(0, 21).Select(i => new ModelDowngrade("openai", $"m{i}", "small")).ToList()).ShouldNotBeNull();
    }
}
