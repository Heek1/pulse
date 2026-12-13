namespace Pulse.Data.Entities;

/// <summary>
/// A check a project runs on the replies of its model calls (docs/decisions/0044).
/// Its results live in the partitioned <c>eval_results</c> table, written with SQL.
/// A rule fills <see cref="Rule"/> and <see cref="Value"/>; a judge fills the
/// criterion, its provider and model, its sample and its daily limit.
/// </summary>
public sealed class Evaluator
{
    public Guid Id { get; set; }

    public Guid ProjectId { get; set; }

    public required string Name { get; set; }

    /// <summary>
    /// <c>rule</c>: a deterministic check Pulse runs on every matching call;
    /// <c>judge</c>: a model grades a sample of them against a criterion.
    /// </summary>
    public required string Kind { get; set; }

    /// <summary>For a rule: <c>contains</c>, <c>not_contains</c>, <c>matches</c>, <c>json</c> or <c>max_length</c>.</summary>
    public string? Rule { get; set; }

    /// <summary>The rule's text, pattern or length; null for <c>json</c>.</summary>
    public string? Value { get; set; }

    /// <summary>Only calls with this span name are checked; null checks every name.</summary>
    public string? SpanName { get; set; }

    /// <summary>Only calls to this model are checked; null checks every model.</summary>
    public string? Model { get; set; }

    /// <summary>For a judge: what a good reply does, in the owner's words.</summary>
    public string? Criterion { get; set; }

    /// <summary>For a judge: <c>openai</c> or <c>anthropic</c>. The project's key for it pays for the gradings.</summary>
    public string? JudgeProvider { get; set; }

    /// <summary>For a judge: the model that grades.</summary>
    public string? JudgeModel { get; set; }

    /// <summary>For a judge: the percentage of matching calls it grades, 1 to 100.</summary>
    public int? SamplePercent { get; set; }

    /// <summary>For a judge: the most calls it grades in a UTC day.</summary>
    public int? DailyLimit { get; set; }

    /// <summary>For a judge: why a grading last failed (<c>key_rejected</c>, <c>refused</c>, …), until one succeeds.</summary>
    public string? LastError { get; set; }

    public DateTimeOffset? LastErrorAt { get; set; }

    public bool Enabled { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}
