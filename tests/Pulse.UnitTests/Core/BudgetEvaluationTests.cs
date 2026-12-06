using Pulse.Core.Audit;
using Pulse.Core.Budgets;
using Pulse.Data.Audit;
using Pulse.Data.Budgets;

namespace Pulse.UnitTests.Core;

public sealed class BudgetEvaluationTests
{
    private static readonly DateTimeOffset Noon = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

    /// <summary>A dollar in every hour of yesterday and in every hour of today before noon.</summary>
    private static List<HourlyCost> DollarAnHourSinceYesterday() =>
        Enumerable.Range(0, 36).Select(h => new HourlyCost(Noon.AddHours(-36 + h), 1m)).ToList();

    [Fact]
    public void History_StartsAtTheMonthOrFourteenDaysAgo_WhicheverIsEarlier()
    {
        BudgetEvaluation.HistoryStart(Noon).ShouldBe(new DateTimeOffset(2026, 11, 22, 0, 0, 0, TimeSpan.Zero));
        BudgetEvaluation.HistoryStart(new DateTimeOffset(2026, 12, 28, 9, 0, 0, TimeSpan.Zero))
            .ShouldBe(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero));
        BudgetEvaluation.HistoryEnd(Noon).ShouldBe(new DateTimeOffset(2026, 12, 7, 0, 0, 0, TimeSpan.Zero));
    }

    [Fact]
    public void Spend_AddsUpTodayAndTheMonth_AndIgnoresHoursOutsideTheWindow()
    {
        HourlyCost[] hours =
        [
            new(Noon.AddHours(-2), 3m),
            new(Noon.AddMinutes(-30), 2m), // an hour need not start on the hour
            new(new DateTimeOffset(2026, 12, 2, 8, 0, 0, TimeSpan.Zero), 5m),
            new(new DateTimeOffset(2026, 11, 25, 9, 0, 0, TimeSpan.Zero), 7m), // last month: history only
            new(new DateTimeOffset(2026, 12, 7, 1, 0, 0, TimeSpan.Zero), 100m), // tomorrow
            new(new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero), 50m), // before the window
        ];

        var status = BudgetEvaluation.Evaluate(Noon, hours, null, null);

        status.Day.Forecast.SpentUsd.ShouldBe(5m);
        status.Month.Forecast.SpentUsd.ShouldBe(10m);
        (status.State, status.Period).ShouldBe((BudgetState.Ok, (BudgetPeriod?)null));
        status.Deciding.ShouldBeNull();
    }

    [Fact]
    public void History_LeavesOutTheDaysBeforeTheFirstCall()
    {
        var status = BudgetEvaluation.Evaluate(Noon, DollarAnHourSinceYesterday(), null, null);

        // One day of history at $24, not fourteen days averaging under $2.
        status.Day.Forecast.MidUsd.ShouldBe(24m);
        status.Month.Forecast.SpentUsd.ShouldBe(36m);
        status.Month.Forecast.MidUsd.ShouldBe(36m + (24m * 25.5m));
    }

    [Fact]
    public void Actual_IsTheRunningTotalAtEachBoundary_EndingNow()
    {
        var status = BudgetEvaluation.Evaluate(Noon.AddMinutes(30), DollarAnHourSinceYesterday(), null, null);

        var day = status.Day.Actual;
        day.Count.ShouldBe(14); // 00:00 to 12:00, then 12:30
        day[0].ShouldBe(new SpendPoint(new DateTimeOffset(2026, 12, 6, 0, 0, 0, TimeSpan.Zero), 0m));
        day[1].SpentUsd.ShouldBe(1m);
        day[12].ShouldBe(new SpendPoint(Noon, 12m));
        day[^1].ShouldBe(new SpendPoint(Noon.AddMinutes(30), 12m));

        status.Month.Actual.Select(p => p.SpentUsd).ShouldBe([0m, 0m, 0m, 0m, 0m, 24m, 36m]);
        status.Month.Actual[0].At.ShouldBe(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero));
    }

    [Fact]
    public void State_IsSetByTheWorsePeriod()
    {
        var today = Enumerable.Range(0, 12).Select(h => new HourlyCost(Noon.AddHours(-12 + h), 1m)).ToList();

        var status = BudgetEvaluation.Evaluate(Noon, today, dailyLimitUsd: 10m, monthlyLimitUsd: 1000m);

        status.Day.State.ShouldBe(BudgetState.Exceeded);
        status.Month.State.ShouldBe(BudgetState.Ok);
        (status.State, status.Period).ShouldBe((BudgetState.Exceeded, BudgetPeriod.Day));
        status.Deciding.ShouldBeSameAs(status.Day);
    }

    [Fact]
    public void GuardState_CarriesTheDecidingPeriod_AndPairsOnlyForADowngradePolicy()
    {
        var today = Enumerable.Range(0, 12).Select(h => new HourlyCost(Noon.AddHours(-12 + h), 1m)).ToList();
        var status = BudgetEvaluation.Evaluate(Noon, today, dailyLimitUsd: 10m, monthlyLimitUsd: null);
        ModelDowngrade[] pairs = [new("openai", "gpt-4.1", "gpt-4.1-mini")];

        var blocked = GuardState.From(BudgetPolicy.Block, pairs, status);
        var downgraded = GuardState.From(BudgetPolicy.Downgrade, pairs, status);

        blocked.ShouldBe(new GuardState(true, "exceeded", "day", "block", 12m, 10m, blocked.Downgrades, Noon, 30));
        blocked.Downgrades.ShouldBeEmpty();
        downgraded.Downgrades.ShouldBe(pairs);
        GuardState.Inactive.Active.ShouldBeFalse();
        GuardState.Inactive.State.ShouldBe("ok");
    }

    [Fact]
    public void Audit_ListsTheBudgetAsItIs_AndCountsPairsThatWouldNotFit()
    {
        var budget = new BudgetSettings(250m, null, BudgetPolicy.Downgrade, [new("openai", "gpt-4.1", "gpt-4.1-mini")], Noon);

        var change = AuditEvents.BudgetUpdated(Guid.NewGuid(), budget);

        change.Action.ShouldBe(AuditActions.BudgetUpdated);
        change.Details.ShouldBe(new Dictionary<string, string>
        {
            ["policy"] = "downgrade",
            ["monthlyUsd"] = "250.00",
            ["downgrades"] = "openai/gpt-4.1 to gpt-4.1-mini",
        });

        var many = Enumerable.Range(0, BudgetRules.MaxDowngrades)
            .Select(i => new ModelDowngrade("openai", $"{i}".PadRight(BudgetRules.MaxModelLength, 'x'), "y".PadRight(BudgetRules.MaxModelLength, 'y')))
            .ToList();
        var crowded = AuditEvents.BudgetUpdated(Guid.NewGuid(), budget with { Downgrades = many });

        crowded.Details!["downgrades"].ShouldBe("20 pairs");
        AuditChain.Details(crowded.Details).Length.ShouldBeLessThanOrEqualTo(AuditEvents.MaxDetailsLength);
    }
}
