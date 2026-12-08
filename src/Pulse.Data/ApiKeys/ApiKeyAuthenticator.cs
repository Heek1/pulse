using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Npgsql;
using Pulse.Core.ApiKeys;

namespace Pulse.Data.ApiKeys;

/// <summary>
/// Resolves a presented ingest key to its project. Argon2id is deliberately
/// slow, so it runs only on a cache miss: a verified key is cached for
/// <see cref="CacheDuration"/> under the SHA-256 of the full key (never the key
/// itself), and concurrent misses for the same key share one verification.
/// A revoked key stops working at once where <see cref="Forget"/> hears of it
/// (decision 0037), and everywhere else within one cache period.
/// </summary>
public sealed partial class ApiKeyAuthenticator(
    NpgsqlDataSource dataSource,
    TimeProvider time,
    ILogger<ApiKeyAuthenticator> logger)
{
    /// <summary>How long a successful verification is reused.</summary>
    public static readonly TimeSpan CacheDuration = TimeSpan.FromSeconds(60);

    private const int MaxCacheEntries = 100_000;

    private readonly ConcurrentDictionary<string, CacheEntry> _cache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Lazy<Task<ApiKeyAuthentication>>> _inflight = new(StringComparer.Ordinal);

    // Bumped by every Forget, so a verification that read the database before
    // a revocation does not put the key back in the cache afterwards.
    private long _generation;

    /// <summary>Authenticates a presented key (for example from <c>Authorization: Bearer</c>).</summary>
    public async Task<ApiKeyAuthentication> AuthenticateAsync(string? presentedKey, CancellationToken cancellationToken)
    {
        if (!ApiKeyFormat.TryParse(presentedKey, out var parts))
        {
            return ApiKeyAuthentication.Malformed;
        }

        var digest = Digest(presentedKey!);
        if (_cache.TryGetValue(digest, out var cached) && cached.ExpiresAt > time.GetUtcNow())
        {
            return cached.Result;
        }

        var verification = _inflight.GetOrAdd(
            digest,
            static (key, state) => new Lazy<Task<ApiKeyAuthentication>>(() => state.Self.VerifyAsync(state.Parts, key)),
            (Self: this, Parts: parts));
        try
        {
            // The shared verification is not cancelled by one caller giving up.
            return await verification.Value.WaitAsync(cancellationToken);
        }
        finally
        {
            _inflight.TryRemove(new KeyValuePair<string, Lazy<Task<ApiKeyAuthentication>>>(digest, verification));
        }
    }

    /// <summary>Drops cached keys that <paramref name="revocation"/> covers, so their next request is checked again.</summary>
    public void Forget(KeyRevocation revocation)
    {
        Interlocked.Increment(ref _generation);
        foreach (var (digest, entry) in _cache)
        {
            if (entry.Result.Principal is { } principal && revocation.Covers(principal))
            {
                _cache.TryRemove(new KeyValuePair<string, CacheEntry>(digest, entry));
            }
        }
    }

    private async Task<ApiKeyAuthentication> VerifyAsync(ApiKeyParts parts, string digest)
    {
        var generation = Interlocked.Read(ref _generation);
        var record = await FindAsync(parts.Prefix);
        if (record is null)
        {
            return ApiKeyAuthentication.Unknown;
        }

        if (record.Revoked)
        {
            return ApiKeyAuthentication.Revoked;
        }

        if (!await ApiKeyHasher.VerifyAsync(parts.Secret, record.SecretHash))
        {
            return ApiKeyAuthentication.Invalid;
        }

        var result = ApiKeyAuthentication.Success(new ApiKeyPrincipal(record.KeyId, record.ProjectId, record.RetentionDays));
        if (_cache.Count >= MaxCacheEntries)
        {
            _cache.Clear();
        }

        if (Interlocked.Read(ref _generation) == generation)
        {
            _cache[digest] = new CacheEntry(result, time.GetUtcNow() + CacheDuration);
        }

        await TouchAsync(record.KeyId);
        return result;
    }

    private async Task<KeyRecord?> FindAsync(string prefix)
    {
        await using var command = dataSource.CreateCommand(
            """
            SELECT k.id, k.project_id, k.secret_hash, k.revoked_at IS NOT NULL, p.retention_days
            FROM api_keys AS k
            JOIN projects AS p ON p.id = k.project_id
            WHERE k.prefix = @prefix
            """);
        command.Parameters.AddWithValue("prefix", prefix);

        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
        {
            return null;
        }

        return new KeyRecord(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetBoolean(3), reader.GetInt16(4));
    }

    // Recorded at most once a minute per key, and only on cache misses, so the
    // hot path never writes to PostgreSQL.
    private async Task TouchAsync(Guid keyId)
    {
        try
        {
            await using var command = dataSource.CreateCommand(
                """
                UPDATE api_keys SET last_used_at = @now
                WHERE id = @id AND (last_used_at IS NULL OR last_used_at < @now - interval '1 minute')
                """);
            command.Parameters.AddWithValue("id", keyId);
            command.Parameters.AddWithValue("now", time.GetUtcNow());
            await command.ExecuteNonQueryAsync();
        }
        catch (NpgsqlException exception)
        {
            LogTouchFailed(logger, exception, keyId);
        }
    }

    private static string Digest(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not record last use of API key {KeyId}")]
    private static partial void LogTouchFailed(ILogger logger, Exception exception, Guid keyId);

    private sealed record KeyRecord(Guid KeyId, Guid ProjectId, string SecretHash, bool Revoked, short RetentionDays);

    private sealed record CacheEntry(ApiKeyAuthentication Result, DateTimeOffset ExpiresAt);
}

/// <summary>Why authentication failed, or that it succeeded.</summary>
public enum ApiKeyAuthenticationStatus
{
    /// <summary>The key is valid and active.</summary>
    Success,

    /// <summary>Not shaped like a Pulse key.</summary>
    Malformed,

    /// <summary>No key has this prefix.</summary>
    Unknown,

    /// <summary>The key was revoked.</summary>
    Revoked,

    /// <summary>The prefix exists but the secret does not match.</summary>
    Invalid,
}

/// <summary>The project and key a request is authenticated as.</summary>
/// <param name="KeyId">The API key's id.</param>
/// <param name="ProjectId">The only project this request may write to.</param>
/// <param name="RetentionDays">The project's retention class.</param>
public sealed record ApiKeyPrincipal(Guid KeyId, Guid ProjectId, short RetentionDays);

/// <summary>Outcome of <see cref="ApiKeyAuthenticator.AuthenticateAsync"/>.</summary>
public sealed record ApiKeyAuthentication(ApiKeyAuthenticationStatus Status, ApiKeyPrincipal? Principal)
{
    public static ApiKeyAuthentication Malformed { get; } = new(ApiKeyAuthenticationStatus.Malformed, null);

    public static ApiKeyAuthentication Unknown { get; } = new(ApiKeyAuthenticationStatus.Unknown, null);

    public static ApiKeyAuthentication Revoked { get; } = new(ApiKeyAuthenticationStatus.Revoked, null);

    public static ApiKeyAuthentication Invalid { get; } = new(ApiKeyAuthenticationStatus.Invalid, null);

    public static ApiKeyAuthentication Success(ApiKeyPrincipal principal) => new(ApiKeyAuthenticationStatus.Success, principal);

    public bool Succeeded => Status == ApiKeyAuthenticationStatus.Success;
}
