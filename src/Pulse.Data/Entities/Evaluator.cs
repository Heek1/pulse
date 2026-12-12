namespace Pulse.Data.Entities;

/// <summary>
/// A check a project runs on the replies of its model calls (docs/decisions/0044).
/// Its results live in the partitioned <c>eval_results</c> table, written with SQL.
/// </summary>
public sealed class Evaluator
{
    public Guid Id { get; set; }

    public Guid ProjectId { get; set; }

    public required string Name { get; set; }

    /// <summary><c>rule</c>: a deterministic check Pulse runs on every matching call.</summary>
    public required string Kind { get; set; }

    /// <summary>For a rule: <c>contains</c>, <c>not_contains</c>, <c>matches</c>, <c>json</c> or <c>max_length</c>.</summary>
    public string? Rule { get; set; }

    /// <summary>The rule's text, pattern or length; null for <c>json</c>.</summary>
    public string? Value { get; set; }

    /// <summary>Only calls with this span name are checked; null checks every name.</summary>
    public string? SpanName { get; set; }

    /// <summary>Only calls to this model are checked; null checks every model.</summary>
    public string? Model { get; set; }

    public bool Enabled { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}
