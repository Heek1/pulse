namespace Pulse.Data.Entities;

/// <summary>
/// A project's spending limits and what the SDK does once one is reached
/// (docs/decisions/0026). At most one per project.
/// </summary>
public sealed class Budget
{
    public Guid ProjectId { get; set; }

    /// <summary>The limit for a UTC calendar month, in whole cents.</summary>
    public decimal? MonthlyUsd { get; set; }

    /// <summary>The limit for a UTC day, in whole cents.</summary>
    public decimal? DailyUsd { get; set; }

    /// <summary><c>warn</c>, <c>downgrade</c> or <c>block</c>.</summary>
    public required string Policy { get; set; }

    /// <summary>The downgrade pairs as a JSON array of <c>{provider, from, to}</c>.</summary>
    public required string Downgrades { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}
