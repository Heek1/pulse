using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Pulse.Api.Auth;
using Pulse.Api.Management;
using Pulse.Core.Replay;
using Pulse.Data;
using Pulse.Data.Audit;
using Pulse.Data.Replay;

namespace Pulse.Api.Replay;

/// <summary>
/// A project's own provider keys, which Replay calls with (docs/decisions/0035).
/// Members see which providers have a key and its last four characters; owners
/// set and remove them. No response ever carries a key.
/// </summary>
internal static class ProviderKeyEndpoints
{
    public static void Map(RouteGroupBuilder v1)
    {
        v1.MapGet("/projects/{projectId:guid}/provider-keys", ListAsync);
        v1.MapPut("/projects/{projectId:guid}/provider-keys/{provider}", SaveAsync);
        v1.MapDelete("/projects/{projectId:guid}/provider-keys/{provider}", RemoveAsync);
    }

    private static async Task<IResult> ListAsync(
        Guid projectId,
        ClaimsPrincipal principal,
        PulseDbContext db,
        CancellationToken cancellationToken)
    {
        if (TenantAccess.Deny(await TenantAccess.ProjectRoleAsync(db, principal, projectId, cancellationToken), ownerOnly: false) is { } denied)
        {
            return denied;
        }

        var keys = await db.ProviderKeys.AsNoTracking()
            .Where(k => k.ProjectId == projectId)
            .OrderBy(k => k.Provider)
            .Select(k => new ProviderKeyView(k.Provider, k.Hint, k.UpdatedAt))
            .ToListAsync(cancellationToken);
        return TypedResults.Ok(new ProviderKeysResponse(ReplayProviders.All, keys));
    }

    /// <summary>Sets or replaces the project's key for one provider.</summary>
    private static async Task<IResult> SaveAsync(
        Guid projectId,
        string provider,
        ProviderKeyRequest? body,
        ClaimsPrincipal principal,
        PulseDbContext db,
        AuditLog audit,
        ProviderKeyVault vault,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (TenantAccess.Deny(await TenantAccess.ProjectRoleAsync(db, principal, projectId, cancellationToken), ownerOnly: true) is { } denied)
        {
            return denied;
        }

        if (!ReplayProviders.IsKnown(provider))
        {
            return UnknownProvider();
        }

        if (ProviderKeyRules.Problem(body?.Key) is { } problem)
        {
            return DashboardProblems.Result(DashboardProblems.ValidationFailed("key", problem));
        }

        var key = body!.Key!;
        var keyProtected = vault.Protect(projectId, provider, key);
        var hint = ProviderKeyRules.Hint(key);
        var now = time.GetUtcNow();
        var actor = AuditActor.User(DashboardClaims.SignedInUserId(principal));
        await audit.InTransactionAsync(async () =>
        {
            var replaced = await db.ProviderKeys.AnyAsync(k => k.ProjectId == projectId && k.Provider == provider, cancellationToken);
            await db.Database.ExecuteSqlAsync(
                $"""
                INSERT INTO provider_keys (project_id, provider, key_protected, hint, created_at, updated_at)
                VALUES ({projectId}, {provider}, {keyProtected}, {hint}, {now}, {now})
                ON CONFLICT (project_id, provider) DO UPDATE SET
                    key_protected = EXCLUDED.key_protected,
                    hint = EXCLUDED.hint,
                    updated_at = EXCLUDED.updated_at
                """,
                cancellationToken);
            return await audit.AppendForProjectAsync(projectId, actor, AuditEvents.ProviderKeySet(projectId, provider, replaced), cancellationToken);
        }, cancellationToken);

        return TypedResults.Ok(new ProviderKeyView(provider, hint, now));
    }

    /// <summary>Removes the project's key for one provider; Replay can no longer call it.</summary>
    private static async Task<IResult> RemoveAsync(
        Guid projectId,
        string provider,
        ClaimsPrincipal principal,
        PulseDbContext db,
        AuditLog audit,
        CancellationToken cancellationToken)
    {
        if (TenantAccess.Deny(await TenantAccess.ProjectRoleAsync(db, principal, projectId, cancellationToken), ownerOnly: true) is { } denied)
        {
            return denied;
        }

        if (!ReplayProviders.IsKnown(provider))
        {
            return UnknownProvider();
        }

        var actor = AuditActor.User(DashboardClaims.SignedInUserId(principal));
        await audit.InTransactionAsync(async () =>
        {
            var removed = await db.Database.ExecuteSqlAsync(
                $"DELETE FROM provider_keys WHERE project_id = {projectId} AND provider = {provider}",
                cancellationToken);
            return removed == 0 ? null : await audit.AppendForProjectAsync(projectId, actor, AuditEvents.ProviderKeyRemoved(projectId, provider), cancellationToken);
        }, cancellationToken);

        return TypedResults.NoContent();
    }

    private static IResult UnknownProvider() => DashboardProblems.Result(DashboardProblems.ValidationFailed(
        "provider",
        $"Replay calls {string.Join(" or ", ReplayProviders.All)}."));
}

/// <summary>A provider key to store. It is encrypted at once and never returned.</summary>
public sealed record ProviderKeyRequest(string? Key);

/// <summary>A stored key as the dashboard sees it: its provider, last four characters and when it was set.</summary>
public sealed record ProviderKeyView(string Provider, string Hint, DateTimeOffset UpdatedAt);

/// <summary>The providers Replay can call, and the keys the project has for them.</summary>
public sealed record ProviderKeysResponse(IReadOnlyList<string> Providers, IReadOnlyList<ProviderKeyView> Keys);
