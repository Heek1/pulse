using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Microsoft.Extensions.Logging;
using Pulse.Data.Redis;
using StackExchange.Redis;

namespace Pulse.Data.ApiKeys;

/// <summary>
/// Keys that must stop working now: one revoked key, or every key of a deleted
/// project (docs/decisions/0037).
/// </summary>
public readonly record struct KeyRevocation
{
    private const string KeyTag = "key:";
    private const string ProjectTag = "project:";

    private KeyRevocation(Guid? keyId, Guid? projectId)
    {
        KeyId = keyId;
        ProjectId = projectId;
    }

    /// <summary>The revoked key, or <c>null</c> when a whole project's keys are revoked.</summary>
    public Guid? KeyId { get; }

    /// <summary>The deleted project, or <c>null</c> when one key is revoked.</summary>
    public Guid? ProjectId { get; }

    public static KeyRevocation Key(Guid keyId) => new(keyId, null);

    public static KeyRevocation Project(Guid projectId) => new(null, projectId);

    /// <summary>Whether a cached key belongs to what is revoked.</summary>
    public bool Covers(ApiKeyPrincipal principal)
    {
        ArgumentNullException.ThrowIfNull(principal);
        return principal.KeyId == KeyId || principal.ProjectId == ProjectId;
    }

    /// <summary>The message on the revocation channel: <c>key:&lt;id&gt;</c> or <c>project:&lt;id&gt;</c>.</summary>
    public override string ToString() => KeyId is { } key
        ? KeyTag + key.ToString("N", CultureInfo.InvariantCulture)
        : ProjectTag + ProjectId!.Value.ToString("N", CultureInfo.InvariantCulture);

    /// <summary>Reads a message from the channel; anything else is ignored.</summary>
    public static bool TryParse([NotNullWhen(true)] string? message, out KeyRevocation revocation)
    {
        revocation = default;
        if (message is null)
        {
            return false;
        }

        if (message.StartsWith(KeyTag, StringComparison.Ordinal)
            && Guid.TryParseExact(message.AsSpan(KeyTag.Length), "N", out var keyId))
        {
            revocation = Key(keyId);
            return true;
        }

        if (message.StartsWith(ProjectTag, StringComparison.Ordinal)
            && Guid.TryParseExact(message.AsSpan(ProjectTag.Length), "N", out var projectId))
        {
            revocation = Project(projectId);
            return true;
        }

        return false;
    }
}

/// <summary>
/// Makes revoked keys stop working everywhere at once: this instance forgets
/// them immediately, and the others hear it on the revocation channel. If
/// Redis is unreachable the others still stop within the authenticator's
/// cache time, as before (docs/decisions/0037).
/// </summary>
public sealed partial class KeyRevocations(
    ApiKeyAuthenticator authenticator,
    IConnectionMultiplexer redis,
    RedisKeys keys,
    ILogger<KeyRevocations> logger)
{
    /// <summary>Forgets the keys here and announces them to the other instances.</summary>
    public async Task AnnounceAsync(KeyRevocation revocation)
    {
        authenticator.Forget(revocation);
        try
        {
            await redis.GetSubscriber().PublishAsync(keys.KeyRevocationChannel, revocation.ToString());
        }
        catch (Exception exception) when (exception is RedisException or TimeoutException or ObjectDisposedException)
        {
            LogNotAnnounced(logger, exception, revocation.ToString());
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not announce revocation {Revocation}; other instances stop accepting it within their key cache time")]
    private static partial void LogNotAnnounced(ILogger logger, Exception exception, string revocation);
}
