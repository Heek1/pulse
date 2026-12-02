namespace Pulse.Data.Entities;

/// <summary>
/// A model's list price from <see cref="ValidFrom"/> until the next price for
/// the same model. Cost is computed when a span is stored, so a later price
/// change never rewrites history.
/// </summary>
public sealed class ModelPrice
{
    /// <summary>Provider id, lowercase: <c>openai</c>, <c>anthropic</c>, <c>google</c>.</summary>
    public required string Provider { get; set; }

    /// <summary>Model id as the provider's API reports it.</summary>
    public required string Model { get; set; }

    public DateTimeOffset ValidFrom { get; set; }

    /// <summary>USD per million input tokens.</summary>
    public decimal InputPerMTok { get; set; }

    /// <summary>USD per million output tokens.</summary>
    public decimal OutputPerMTok { get; set; }
}
