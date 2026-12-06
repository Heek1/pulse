namespace Pulse.Core.Budgets;

/// <summary>What a project spent in one UTC hour.</summary>
public readonly record struct HourlyCost(DateTimeOffset Hour, decimal CostUsd);

/// <summary>What had been spent since the start of a period by <see cref="At"/>.</summary>
public readonly record struct SpendPoint(DateTimeOffset At, decimal SpentUsd);

/// <summary>How one period stands: its forecast, its limit if one is set, and its state.</summary>
/// <param name="Forecast">Where the period is heading, from now to its end.</param>
/// <param name="LimitUsd">The period's limit, if one is set.</param>
/// <param name="State">How spend stands against the limit.</param>
/// <param name="Actual">Spend so far, from the start of the period to now, at every hour (day) or day (month) boundary.</param>
public sealed record PeriodStatus(PeriodForecast Forecast, decimal? LimitUsd, BudgetState State, IReadOnlyList<SpendPoint> Actual);

/// <summary>Where a project's spend stands today and this month (docs/decisions/0026).</summary>
/// <param name="EvaluatedAt">When it was worked out.</param>
/// <param name="Day">Today.</param>
/// <param name="Month">This month.</param>
/// <param name="State">The worse of the two.</param>
/// <param name="Period">The period that set <paramref name="State"/>, or <see langword="null"/> when both are fine.</param>
public sealed record BudgetStatus(DateTimeOffset EvaluatedAt, PeriodStatus Day, PeriodStatus Month, BudgetState State, BudgetPeriod? Period)
{
    /// <summary>The period that set the state, or <see langword="null"/> when both are fine.</summary>
    public PeriodStatus? Deciding => Period switch
    {
        BudgetPeriod.Day => Day,
        BudgetPeriod.Month => Month,
        _ => null,
    };
}

/// <summary>Turns hourly spend into the day's and the month's forecast and state.</summary>
public static class BudgetEvaluation
{
    private static readonly TimeSpan OneDay = TimeSpan.FromDays(1);

    /// <summary>
    /// The first hour <see cref="Evaluate"/> reads: the start of the month, or
    /// <see cref="BudgetForecast.MonthHistoryDays"/> days before today, whichever is earlier.
    /// </summary>
    public static DateTimeOffset HistoryStart(DateTimeOffset now)
    {
        var history = BudgetForecast.Bounds(BudgetPeriod.Day, now).Start - (BudgetForecast.MonthHistoryDays * OneDay);
        var month = BudgetForecast.Bounds(BudgetPeriod.Month, now).Start;
        return history < month ? history : month;
    }

    /// <summary>The end of today: no hour after it is read.</summary>
    public static DateTimeOffset HistoryEnd(DateTimeOffset now) => BudgetForecast.Bounds(BudgetPeriod.Day, now).End;

    /// <summary>
    /// Evaluates both periods from the hours since <see cref="HistoryStart"/>. Days
    /// before the first hour with any calls are left out of the history instead of
    /// counting as days that cost nothing, so a new project is not forecast as cheap.
    /// </summary>
    /// <param name="now">The current time.</param>
    /// <param name="hours">Spend per hour; hours without calls may be missing, and hours outside the window are ignored.</param>
    /// <param name="dailyLimitUsd">The daily limit, if one is set.</param>
    /// <param name="monthlyLimitUsd">The monthly limit, if one is set.</param>
    public static BudgetStatus Evaluate(DateTimeOffset now, IReadOnlyList<HourlyCost> hours, decimal? dailyLimitUsd, decimal? monthlyLimitUsd)
    {
        ArgumentNullException.ThrowIfNull(hours);
        var (today, end) = BudgetForecast.Bounds(BudgetPeriod.Day, now);
        var monthStart = BudgetForecast.Bounds(BudgetPeriod.Month, now).Start;
        var start = HistoryStart(now);

        var byHour = new Dictionary<DateTimeOffset, decimal>();
        foreach (var (hour, cost) in hours)
        {
            var at = TruncateToHour(hour);
            if (at >= start && at < end)
            {
                byHour[at] = byHour.GetValueOrDefault(at) + cost;
            }
        }

        var daySpent = byHour.Where(h => h.Key >= today).Sum(h => h.Value);
        var monthSpent = byHour.Where(h => h.Key >= monthStart).Sum(h => h.Value);

        var days = new List<IReadOnlyList<decimal>>();
        var totals = new List<decimal>();
        if (byHour.Count > 0)
        {
            var first = BudgetForecast.Bounds(BudgetPeriod.Day, byHour.Keys.Min()).Start;
            var from = first > start ? first : start;
            for (var day = from; day < today; day += OneDay)
            {
                var costs = new decimal[24];
                for (var h = 0; h < 24; h++)
                {
                    costs[h] = byHour.GetValueOrDefault(day.AddHours(h));
                }

                days.Add(costs);
                totals.Add(costs.Sum());
            }
        }

        var oneHour = TimeSpan.FromHours(1);
        var dayActual = Actual(byHour, today, now, oneHour);
        var monthActual = Actual(byHour, monthStart, now, OneDay);
        var dayForecast = BudgetForecast.ForDay(now, daySpent, days);
        var monthForecast = BudgetForecast.ForMonth(now, monthSpent, totals);
        var dayState = BudgetForecast.StateOf(daySpent, dayForecast.MidUsd, dailyLimitUsd);
        var monthState = BudgetForecast.StateOf(monthSpent, monthForecast.MidUsd, monthlyLimitUsd);
        var (state, period) = BudgetForecast.Worst(dayState, monthState);
        return new BudgetStatus(
            now.ToUniversalTime(),
            new PeriodStatus(dayForecast, dailyLimitUsd, dayState, dayActual),
            new PeriodStatus(monthForecast, monthlyLimitUsd, monthState, monthActual),
            state,
            period);
    }

    /// <summary>Cumulative spend from <paramref name="start"/> at every <paramref name="step"/> up to <paramref name="now"/>, then at now.</summary>
    private static List<SpendPoint> Actual(Dictionary<DateTimeOffset, decimal> byHour, DateTimeOffset start, DateTimeOffset now, TimeSpan step)
    {
        var hours = byHour.Where(h => h.Key >= start).OrderBy(h => h.Key).ToList();
        var points = new List<SpendPoint>();
        var spent = 0m;
        var next = 0;
        var at = start;
        for (; at <= now; at += step)
        {
            while (next < hours.Count && hours[next].Key < at)
            {
                spent += hours[next++].Value;
            }

            points.Add(new SpendPoint(at, spent));
        }

        var total = spent + hours.Skip(next).Sum(h => h.Value);
        if (points[^1].At < now.ToUniversalTime())
        {
            points.Add(new SpendPoint(now.ToUniversalTime(), total));
        }

        return points;
    }

    private static DateTimeOffset TruncateToHour(DateTimeOffset value)
    {
        var utc = value.ToUniversalTime();
        return new DateTimeOffset(utc.Year, utc.Month, utc.Day, utc.Hour, 0, 0, TimeSpan.Zero);
    }
}
