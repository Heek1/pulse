namespace Pulse.Data.Entities;

/// <summary>
/// A project's own key for one LLM provider, which Replay calls with
/// (docs/decisions/0035). At most one per project and provider.
/// </summary>
public sealed class ProviderKey
{
    public Guid ProjectId { get; set; }

    /// <summary><c>openai</c> or <c>anthropic</c>.</summary>
    public required string Provider { get; set; }

    /// <summary>The key, encrypted with Data Protection; never sent back to a client.</summary>
    public required string KeyProtected { get; set; }

    /// <summary>The key's last four characters, which the dashboard shows.</summary>
    public required string Hint { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}
