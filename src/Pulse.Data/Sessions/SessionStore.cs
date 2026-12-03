using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Pulse.Data.Entities;

namespace Pulse.Data.Sessions;

/// <summary>The signed-in user behind a valid session.</summary>
public sealed record SessionUser(Guid UserId, string Login, string? Name, string? AvatarUrl);

/// <summary>A new session: the token for the cookie (the only copy) and when the cookie should expire.</summary>
public sealed record NewSession(string Token, DateTimeOffset CookieExpiresAt);

/// <summary>
/// Server-side dashboard sessions (decision 0015). A token is 256 random bits;
/// only its SHA-256 hash is stored. Sessions expire after <see cref="IdleTimeout"/>
/// without use and <see cref="Lifetime"/> after sign-in, whichever comes first.
/// </summary>
public sealed class SessionStore(PulseDbContext db, TimeProvider time)
{
    public static readonly TimeSpan IdleTimeout = TimeSpan.FromDays(7);

    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(30);

    /// <summary>The expiry is moved at most this often per session, so reads rarely write.</summary>
    internal static readonly TimeSpan RenewInterval = TimeSpan.FromHours(1);

    private const int TokenBytes = 32;

    /// <summary>Base64url of 32 bytes; anything longer cannot be a token and is not even hashed.</summary>
    private const int TokenLength = 43;

    /// <summary>
    /// Starts a session for <paramref name="userId"/>. The session the browser
    /// presented before signing in, if any, is deleted: every sign-in gets a new
    /// token, so a planted token can never become an authenticated one.
    /// </summary>
    public async Task<NewSession> CreateAsync(Guid userId, string? previousToken, CancellationToken cancellationToken)
    {
        if (previousToken is not null)
        {
            await DeleteAsync(previousToken, cancellationToken);
        }

        var token = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(TokenBytes));
        var now = time.GetUtcNow();
        db.Sessions.Add(new Session { TokenHash = Hash(token), UserId = userId, CreatedAt = now, ExpiresAt = now + IdleTimeout });
        await db.SaveChangesAsync(cancellationToken);
        return new NewSession(token, now + Lifetime);
    }

    /// <summary>The user of a live session, or <c>null</c> for an unknown, expired or malformed token.</summary>
    public async Task<SessionUser?> FindAsync(string token, CancellationToken cancellationToken)
    {
        if (token.Length != TokenLength)
        {
            return null;
        }

        var hash = Hash(token);
        var now = time.GetUtcNow();
        var found = await (
                from session in db.Sessions.AsNoTracking()
                join user in db.Users.AsNoTracking() on session.UserId equals user.Id
                where session.TokenHash == hash && session.ExpiresAt > now
                select new { session.CreatedAt, session.ExpiresAt, User = new SessionUser(user.Id, user.Login, user.Name, user.AvatarUrl) })
            .SingleOrDefaultAsync(cancellationToken);
        if (found is null)
        {
            return null;
        }

        var renewed = Min(now + IdleTimeout, found.CreatedAt + Lifetime);
        if (renewed - found.ExpiresAt >= RenewInterval)
        {
            await db.Sessions
                .Where(session => session.TokenHash == hash)
                .ExecuteUpdateAsync(set => set.SetProperty(session => session.ExpiresAt, renewed), cancellationToken);
        }

        return found.User;
    }

    /// <summary>Ends one session (sign-out). Unknown tokens are ignored.</summary>
    public async Task DeleteAsync(string token, CancellationToken cancellationToken)
    {
        if (token.Length != TokenLength)
        {
            return;
        }

        var hash = Hash(token);
        await db.Sessions.Where(session => session.TokenHash == hash).ExecuteDeleteAsync(cancellationToken);
    }

    /// <summary>Ends every session of a user ("sign out everywhere"); returns how many there were.</summary>
    public Task<int> DeleteAllAsync(Guid userId, CancellationToken cancellationToken) =>
        db.Sessions.Where(session => session.UserId == userId).ExecuteDeleteAsync(cancellationToken);

    /// <summary>Removes expired sessions; returns how many.</summary>
    public Task<int> DeleteExpiredAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        return db.Sessions.Where(session => session.ExpiresAt <= now).ExecuteDeleteAsync(cancellationToken);
    }

    private static byte[] Hash(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));

    private static DateTimeOffset Min(DateTimeOffset a, DateTimeOffset b) => a < b ? a : b;
}
