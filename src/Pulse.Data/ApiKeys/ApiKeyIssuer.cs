using Microsoft.EntityFrameworkCore;
using Npgsql;
using Pulse.Core.ApiKeys;
using Pulse.Data.Entities;

namespace Pulse.Data.ApiKeys;

/// <summary>Creates and revokes ingest keys. Every operation is scoped to one project.</summary>
public sealed class ApiKeyIssuer(PulseDbContext db, ApiKeyHasher hasher, TimeProvider time)
{
    private const int MaxNameLength = 100;
    private const int MaxAttempts = 3;

    /// <summary>
    /// Creates a key for <paramref name="projectId"/>. The returned plaintext key is
    /// the only copy that will ever exist; it is not stored.
    /// </summary>
    public async Task<IssuedApiKey> IssueAsync(Guid projectId, string name, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(name.Length, MaxNameLength, nameof(name));

        for (var attempt = 1; ; attempt++)
        {
            var parts = ApiKeyFormat.Generate();
            var key = new ApiKey
            {
                Id = Guid.CreateVersion7(),
                ProjectId = projectId,
                Prefix = parts.Prefix,
                SecretHash = await hasher.HashAsync(parts.Secret),
                Name = name.Trim(),
                CreatedAt = time.GetUtcNow(),
            };
            db.ApiKeys.Add(key);

            try
            {
                await db.SaveChangesAsync(cancellationToken);
                return new IssuedApiKey(key.Id, parts.Prefix, parts.ToKey());
            }
            catch (DbUpdateException exception) when (
                attempt < MaxAttempts
                && exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
            {
                // 50-bit prefix collision: astronomically rare, but retry with a new key.
                db.Entry(key).State = EntityState.Detached;
            }
        }
    }

    /// <summary>
    /// Revokes a key of <paramref name="projectId"/>. Returns <c>false</c> when the key
    /// does not exist, belongs to another project, or is already revoked.
    /// </summary>
    public async Task<bool> RevokeAsync(Guid projectId, Guid keyId, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var updated = await db.ApiKeys
            .Where(k => k.Id == keyId && k.ProjectId == projectId && k.RevokedAt == null)
            .ExecuteUpdateAsync(setters => setters.SetProperty(k => k.RevokedAt, now), cancellationToken);
        return updated == 1;
    }
}

/// <summary>A newly created key.</summary>
/// <param name="Id">The key's id.</param>
/// <param name="Prefix">Public prefix, shown in key lists.</param>
/// <param name="Key">The full key. Show it once; it cannot be recovered.</param>
public sealed record IssuedApiKey(Guid Id, string Prefix, string Key)
{
    /// <summary>Never print the key by accident.</summary>
    public override string ToString() => $"IssuedApiKey {{ Id = {Id}, Prefix = {Prefix} }}";
}
