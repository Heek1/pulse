namespace Pulse.Data.Entities;

/// <summary>
/// A signed-in dashboard browser (decision 0015). The cookie holds a random
/// token; only its SHA-256 hash is stored, so the table never contains a usable
/// session.
/// </summary>
public sealed class Session
{
    /// <summary>SHA-256 of the session token.</summary>
    public required byte[] TokenHash { get; set; }

    public Guid UserId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>Moves forward with use, never past <see cref="CreatedAt"/> plus the absolute lifetime.</summary>
    public DateTimeOffset ExpiresAt { get; set; }
}
