namespace Pulse.Core.Budgets;

/// <summary>The two budget periods, both on UTC boundaries.</summary>
public enum BudgetPeriod
{
    Day,
    Month,
}

/// <summary>How a period stands against its limit (docs/decisions/0026), from best to worst.</summary>
public enum BudgetState
{
    Ok,
    Nearing,
    Exceeded,
}

/// <summary>One step of the forecast cone: what will have been spent by then, from p10 to p90.</summary>
public readonly record struct ConePoint(DateTimeOffset At, decimal LowUsd, decimal MidUsd, decimal HighUsd);

/// <summary>Where a period stands and where it is heading.</summary>
/// <param name="Period">The day or the month.</param>
/// <param name="Start">The period's first instant.</param>
/// <param name="End">The first instant after it.</param>
/// <param name="SpentUsd">What has been spent since <paramref name="Start"/>.</param>
/// <param name="LowUsd">The 10th percentile of what the period will end at.</param>
/// <param name="MidUsd">The expected end of the period.</param>
/// <param name="HighUsd">The 90th percentile of what the period will end at.</param>
/// <param name="Cone">From now to <paramref name="End"/>, at every hour (day) or day (month) boundary.</param>
public sealed record PeriodForecast(
    BudgetPeriod Period,
    DateTimeOffset Start,
    DateTimeOffset End,
    decimal SpentUsd,
    decimal LowUsd,
    decimal MidUsd,
    decimal HighUsd,
    IReadOnlyList<ConePoint> Cone);

/// <summary>
/// Forecasts where a day and a month of spend will end, from history alone
/// (docs/decisions/0026). The day follows the app's daily rhythm: each remaining
/// hour is expected to cost what that hour cost on average over the last
/// <see cref="DayHistoryDays"/> days. The month spreads the mean and spread of
/// the last <see cref="MonthHistoryDays"/> days over the days left. The cone runs
/// from the 10th to the 90th percentile and never drops below what is spent.
/// </summary>
public static class BudgetForecast
{
    /// <summary>The 90th percentile of the standard normal distribution.</summary>
    public const double Z = 1.2815515655446004;

    /// <summary>Full days of hourly history the day's forecast reads.</summary>
    public const int DayHistoryDays = 7;

    /// <summary>Full days of history the month's forecast reads.</summary>
    public const int MonthHistoryDays = 14;

    /// <summary>A period is nearing its limit from this share of it on.</summary>
    public const decimal NearingShare = 0.8m;

    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);
    private static readonly TimeSpan Day = TimeSpan.FromDays(1);

    /// <summary>The UTC day or month that contains <paramref name="now"/>.</summary>
    public static (DateTimeOffset Start, DateTimeOffset End) Bounds(BudgetPeriod period, DateTimeOffset now)
    {
        var utc = now.ToUniversalTime();
        var day = new DateTimeOffset(utc.Year, utc.Month, utc.Day, 0, 0, 0, TimeSpan.Zero);
        var month = new DateTimeOffset(utc.Year, utc.Month, 1, 0, 0, 0, TimeSpan.Zero);
        return period switch
        {
            BudgetPeriod.Day => (day, day + Day),
            BudgetPeriod.Month => (month, month.AddMonths(1)),
            _ => throw new ArgumentOutOfRangeException(nameof(period)),
        };
    }

    /// <summary>Today's forecast.</summary>
    /// <param name="now">The current time.</param>
    /// <param name="spentUsd">What has been spent today so far.</param>
    /// <param name="history">The full days before today, oldest first, each as 24 hourly costs; only the last <see cref="DayHistoryDays"/> are read.</param>
    public static PeriodForecast ForDay(DateTimeOffset now, decimal spentUsd, IReadOnlyList<IReadOnlyList<decimal>> history)
    {
        ArgumentNullException.ThrowIfNull(history);
        var (start, end) = Bounds(BudgetPeriod.Day, now);
        var days = history.Skip(Math.Max(0, history.Count - DayHistoryDays)).ToList();
        if (days.Any(d => d.Count != 24))
        {
            throw new ArgumentException("Each day of history has 24 hourly costs.", nameof(history));
        }

        var elapsed = now.ToUniversalTime() - start;
        var hour = (int)Math.Floor(elapsed / Hour);
        var leftOfHour = 1 - ((elapsed - (hour * Hour)) / Hour);
        var cone = new List<ConePoint> { Point(now.ToUniversalTime(), spentUsd, 0, 0) };
        double mean = 0, variance = 0;
        for (var h = hour; h < 24; h++)
        {
            var share = h == hour ? leftOfHour : 1;
            var (hourMean, hourVariance) = Moments(days.Select(d => (double)d[h]).ToList());
            mean += share * hourMean;
            variance += share * hourVariance;
            cone.Add(Point(start + ((h + 1) * Hour), spentUsd, mean, variance));
        }

        return Forecast(BudgetPeriod.Day, start, end, spentUsd, cone);
    }

    /// <summary>This month's forecast.</summary>
    /// <param name="now">The current time.</param>
    /// <param name="spentUsd">What has been spent this month so far.</param>
    /// <param name="history">The cost of each full day before today, oldest first; only the last <see cref="MonthHistoryDays"/> are read.</param>
    public static PeriodForecast ForMonth(DateTimeOffset now, decimal spentUsd, IReadOnlyList<decimal> history)
    {
        ArgumentNullException.ThrowIfNull(history);
        var (start, end) = Bounds(BudgetPeriod.Month, now);
        var (mean, variance) = Moments(history.Skip(Math.Max(0, history.Count - MonthHistoryDays)).Select(d => (double)d).ToList());
        var from = now.ToUniversalTime();
        var cone = new List<ConePoint> { Point(from, spentUsd, 0, 0) };
        for (var at = Bounds(BudgetPeriod.Day, from).End; at <= end; at += Day)
        {
            var days = (at - from) / Day;
            cone.Add(Point(at, spentUsd, mean * days, variance * days));
        }

        return Forecast(BudgetPeriod.Month, start, end, spentUsd, cone);
    }

    /// <summary>How a period stands: exceeded once spend reaches the limit; nearing from 80% of it, or when the expected end is over it.</summary>
    public static BudgetState StateOf(decimal spentUsd, decimal expectedUsd, decimal? limitUsd)
    {
        if (limitUsd is not { } limit)
        {
            return BudgetState.Ok;
        }

        if (spentUsd >= limit)
        {
            return BudgetState.Exceeded;
        }

        return spentUsd >= limit * NearingShare || expectedUsd > limit ? BudgetState.Nearing : BudgetState.Ok;
    }

    /// <summary>The worse of the two periods and the one that set it; the month wins a tie, since it lasts longer.</summary>
    public static (BudgetState State, BudgetPeriod? Period) Worst(BudgetState day, BudgetState month) =>
        month >= day && month != BudgetState.Ok ? (month, BudgetPeriod.Month)
        : day != BudgetState.Ok ? (day, BudgetPeriod.Day)
        : (BudgetState.Ok, null);

    private static PeriodForecast Forecast(BudgetPeriod period, DateTimeOffset start, DateTimeOffset end, decimal spentUsd, List<ConePoint> cone)
    {
        var last = cone[^1];
        return new PeriodForecast(period, start, end, spentUsd, last.LowUsd, last.MidUsd, last.HighUsd, cone);
    }

    private static ConePoint Point(DateTimeOffset at, decimal spentUsd, double mean, double variance)
    {
        var band = Z * Math.Sqrt(variance);
        var mid = spentUsd + Money(mean);
        return new ConePoint(at, Math.Max(spentUsd, spentUsd + Money(mean - band)), mid, spentUsd + Money(mean + band));
    }

    /// <summary>The mean and the sample variance; no spread from fewer than two values.</summary>
    private static (double Mean, double Variance) Moments(List<double> values)
    {
        if (values.Count == 0)
        {
            return (0, 0);
        }

        var mean = values.Average();
        var variance = values.Count < 2 ? 0 : values.Sum(v => (v - mean) * (v - mean)) / (values.Count - 1);
        return (mean, variance);
    }

    private static decimal Money(double usd) => Math.Round((decimal)usd, 4, MidpointRounding.AwayFromZero);
}
