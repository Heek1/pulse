using System.Globalization;
using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Pulse.Api.Auth;
using Pulse.Core.Retention;
using Pulse.Data;
using Pulse.Data.ApiKeys;
using Pulse.Data.Audit;
using Pulse.Data.Entities;
using Pulse.Data.Tenancy;

namespace Pulse.Api.Management;

/// <summary>Projects and their ingest keys.</summary>
internal static partial class ProjectEndpoints
{
    public const int MaxProjectsPerOrganization = 50;
    public const int MaxActiveKeysPerProject = 20;

    /// <summary>Key lists show the most recent keys, revoked ones included.</summary>
    public const int MaxListedKeys = 100;

    public static void Map(RouteGroupBuilder v1)
    {
        v1.MapGet("/organizations/{organizationId:guid}/projects", ListAsync);
        v1.MapPost("/organizations/{organizationId:guid}/projects", CreateAsync);
        v1.MapGet("/projects/{projectId:guid}", GetAsync);
        v1.MapPatch("/projects/{projectId:guid}", UpdateAsync);
        v1.MapDelete("/projects/{projectId:guid}", DeleteAsync);
        v1.MapGet("/projects/{projectId:guid}/keys", ListKeysAsync);
        v1.MapPost("/projects/{projectId:guid}/keys", CreateKeyAsync);
        v1.MapDelete("/projects/{projectId:guid}/keys/{keyId:guid}", RevokeKeyAsync);
    }

    private static async Task<IResult> ListAsync(
        Guid organizationId, ClaimsPrincipal principal, PulseDbContext db, CancellationToken cancellationToken)
    {
        var role = await TenantAccess.RoleAsync(db, principal, organizationId, cancellationToken);
        if (TenantAccess.Deny(role, ownerOnly: false) is { } denied)
        {
            return denied;
        }

        var projects = await db.Projects.AsNoTracking()
            .Where(p => p.OrganizationId == organizationId)
            .OrderBy(p => p.Name).ThenBy(p => p.Id)
            .ToListAsync(cancellationToken);
        return TypedResults.Ok(projects.Select(ToView).ToList());
    }

    private static async Task<IResult> CreateAsync(
        Guid organizationId,
        CreateProjectRequest? body,
        ClaimsPrincipal principal,
        PulseDbContext db,
        AuditLog audit,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        var role = await TenantAccess.RoleAsync(db, principal, organizationId, cancellationToken);
        if (TenantAccess.Deny(role, ownerOnly: true) is { } denied)
        {
            return denied;
        }

        if (!Input.TryName(body?.Name, out var name))
        {
            return InvalidName();
        }

        var slug = body!.Slug ?? Input.SlugFrom(name);
        if (!ProjectProvisioner.IsValidSlug(slug))
        {
            return DashboardProblems.Result(DashboardProblems.ValidationFailed(
                "slug", $"1 to {Input.MaxSlugLength} lowercase letters, digits or dashes, starting and ending with a letter or digit."));
        }

        var retentionDays = body.RetentionDays ?? RetentionPolicy.DefaultDays;
        if (!RetentionPolicy.IsAllowed(retentionDays))
        {
            return InvalidRetention();
        }

        var existing = await db.Projects.Where(p => p.OrganizationId == organizationId).Select(p => p.Slug).ToListAsync(cancellationToken);
        if (existing.Contains(slug, StringComparer.Ordinal))
        {
            return DashboardProblems.Result(DashboardProblems.SlugTaken(slug));
        }

        if (existing.Count >= MaxProjectsPerOrganization)
        {
            return DashboardProblems.Result(DashboardProblems.LimitReached("projects per organisation", MaxProjectsPerOrganization));
        }

        var project = new Project
        {
            Id = Guid.CreateVersion7(),
            OrganizationId = organizationId,
            Name = name,
            Slug = slug,
            RetentionDays = (short)retentionDays,
            CreatedAt = time.GetUtcNow(),
        };
        db.Projects.Add(project);
        var actor = AuditActor.User(DashboardClaims.SignedInUserId(principal));
        try
        {
            await audit.InTransactionAsync(async () =>
            {
                await db.SaveChangesAsync(cancellationToken);
                return await audit.AppendAsync(organizationId, actor, AuditEvents.ProjectCreated(project), cancellationToken);
            }, cancellationToken);
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return DashboardProblems.Result(DashboardProblems.SlugTaken(slug)); // created concurrently
        }

        return TypedResults.Created((string?)null, ToView(project));
    }

    private static async Task<IResult> GetAsync(
        Guid projectId, ClaimsPrincipal principal, PulseDbContext db, CancellationToken cancellationToken)
    {
        var access = await TenantAccess.ProjectAsync(db, principal, projectId, cancellationToken);
        return TenantAccess.Deny(access?.Role, ownerOnly: false) ?? TypedResults.Ok(ToView(access!.Project));
    }

    /// <summary>Renames a project or changes its retention; the slug never changes.</summary>
    private static async Task<IResult> UpdateAsync(
        Guid projectId, UpdateProjectRequest? body, ClaimsPrincipal principal, PulseDbContext db, AuditLog audit, CancellationToken cancellationToken)
    {
        var access = await TenantAccess.ProjectAsync(db, principal, projectId, cancellationToken);
        if (TenantAccess.Deny(access?.Role, ownerOnly: true) is { } denied)
        {
            return denied;
        }

        var project = access!.Project;
        var changes = new Dictionary<string, string>();
        if (body?.Name is not null)
        {
            if (!Input.TryName(body.Name, out var name))
            {
                return InvalidName();
            }

            if (!string.Equals(project.Name, name, StringComparison.Ordinal))
            {
                changes["name"] = name;
                project.Name = name;
            }
        }

        if (body?.RetentionDays is { } retentionDays)
        {
            if (!RetentionPolicy.IsAllowed(retentionDays))
            {
                return InvalidRetention();
            }

            // Applies to traces that start arriving afterwards (decision 0008).
            if (project.RetentionDays != retentionDays)
            {
                changes["retentionDays"] = retentionDays.ToString(CultureInfo.InvariantCulture);
                project.RetentionDays = (short)retentionDays;
            }
        }

        if (changes.Count > 0)
        {
            var actor = AuditActor.User(DashboardClaims.SignedInUserId(principal));
            await audit.InTransactionAsync(async () =>
            {
                await db.SaveChangesAsync(cancellationToken);
                return await audit.AppendForProjectAsync(projectId, actor, AuditEvents.ProjectUpdated(projectId, changes), cancellationToken);
            }, cancellationToken);
        }

        return TypedResults.Ok(ToView(project));
    }

    /// <summary>
    /// Deletes a project and everything in it (decision 0037). The caller confirms
    /// with the project's slug. Its keys, budget, alert rules and provider keys go
    /// in the same transaction and its keys stop working at once; the workers then
    /// remove its traces and rollups. The audit entry stays.
    /// </summary>
    private static async Task<IResult> DeleteAsync(
        Guid projectId,
        string? confirm,
        ClaimsPrincipal principal,
        PulseDbContext db,
        AuditLog audit,
        KeyRevocations revocations,
        TimeProvider time,
        ILogger<ManagementLog> logger,
        CancellationToken cancellationToken)
    {
        var access = await TenantAccess.ProjectAsync(db, principal, projectId, cancellationToken);
        if (TenantAccess.Deny(access?.Role, ownerOnly: true) is { } denied)
        {
            return denied;
        }

        var project = access!.Project;
        if (!string.Equals(confirm, project.Slug, StringComparison.Ordinal))
        {
            return DashboardProblems.Result(DashboardProblems.ValidationFailed("confirm", "The project's slug, to confirm the deletion."));
        }

        var actorId = DashboardClaims.SignedInUserId(principal);
        await audit.InTransactionAsync(async () =>
        {
            db.DeletedProjects.Add(new DeletedProject { ProjectId = project.Id, OrganizationId = project.OrganizationId, DeletedAt = time.GetUtcNow() });
            db.Projects.Remove(project);
            await db.SaveChangesAsync(cancellationToken);
            return await audit.AppendAsync(project.OrganizationId, AuditActor.User(actorId), AuditEvents.ProjectDeleted(project), cancellationToken);
        }, cancellationToken);

        await revocations.AnnounceAsync(KeyRevocation.Project(projectId));
        LogProjectDeleted(logger, actorId, projectId);
        return TypedResults.NoContent();
    }

    private static async Task<IResult> ListKeysAsync(
        Guid projectId, ClaimsPrincipal principal, PulseDbContext db, CancellationToken cancellationToken)
    {
        var access = await TenantAccess.ProjectAsync(db, principal, projectId, cancellationToken);
        if (TenantAccess.Deny(access?.Role, ownerOnly: false) is { } denied)
        {
            return denied;
        }

        var keys = await db.ApiKeys.AsNoTracking()
            .Where(k => k.ProjectId == projectId)
            .OrderByDescending(k => k.CreatedAt).ThenByDescending(k => k.Id)
            .Take(MaxListedKeys)
            .Select(k => new ApiKeyView(k.Id, k.Name, k.Prefix, k.CreatedAt, k.LastUsedAt, k.RevokedAt))
            .ToListAsync(cancellationToken);
        return TypedResults.Ok(keys);
    }

    private static async Task<IResult> CreateKeyAsync(
        Guid projectId,
        NameRequest? body,
        ClaimsPrincipal principal,
        PulseDbContext db,
        ApiKeyIssuer issuer,
        ILogger<ManagementLog> logger,
        CancellationToken cancellationToken)
    {
        var access = await TenantAccess.ProjectAsync(db, principal, projectId, cancellationToken);
        if (TenantAccess.Deny(access?.Role, ownerOnly: true) is { } denied)
        {
            return denied;
        }

        if (!Input.TryName(body?.Name, out var name))
        {
            return InvalidName();
        }

        if (await db.ApiKeys.CountAsync(k => k.ProjectId == projectId && k.RevokedAt == null, cancellationToken) >= MaxActiveKeysPerProject)
        {
            return DashboardProblems.Result(DashboardProblems.LimitReached("active keys per project", MaxActiveKeysPerProject));
        }

        var actorId = DashboardClaims.SignedInUserId(principal);
        var issued = await issuer.IssueAsync(projectId, name, AuditActor.User(actorId), cancellationToken);
        LogKeyCreated(logger, actorId, issued.Id, issued.Prefix, projectId);
        return TypedResults.Created((string?)null, new CreatedApiKey(issued.Id, name, issued.Prefix, issued.Key));
    }

    /// <summary>Revoking is idempotent; the key stops working at once on every API instance (decision 0037).</summary>
    private static async Task<IResult> RevokeKeyAsync(
        Guid projectId,
        Guid keyId,
        ClaimsPrincipal principal,
        PulseDbContext db,
        ApiKeyIssuer issuer,
        KeyRevocations revocations,
        ILogger<ManagementLog> logger,
        CancellationToken cancellationToken)
    {
        var access = await TenantAccess.ProjectAsync(db, principal, projectId, cancellationToken);
        if (TenantAccess.Deny(access?.Role, ownerOnly: true) is { } denied)
        {
            return denied;
        }

        if (!await db.ApiKeys.AnyAsync(k => k.Id == keyId && k.ProjectId == projectId, cancellationToken))
        {
            return DashboardProblems.Result(DashboardProblems.NotFound());
        }

        var actorId = DashboardClaims.SignedInUserId(principal);
        if (await issuer.RevokeAsync(projectId, keyId, AuditActor.User(actorId), cancellationToken))
        {
            await revocations.AnnounceAsync(KeyRevocation.Key(keyId));
            LogKeyRevoked(logger, actorId, keyId, projectId);
        }

        return TypedResults.NoContent();
    }

    private static ProjectView ToView(Project project) =>
        new(project.Id, project.OrganizationId, project.Name, project.Slug, project.RetentionDays, project.CreatedAt);

    private static IResult InvalidName() =>
        DashboardProblems.Result(DashboardProblems.ValidationFailed("name", $"1 to {Input.MaxNameLength} characters, without control characters."));

    private static IResult InvalidRetention() =>
        DashboardProblems.Result(DashboardProblems.ValidationFailed(
            "retentionDays", $"One of {string.Join(", ", RetentionPolicy.AllowedDays)} days."));

    [LoggerMessage(Level = LogLevel.Information, Message = "User {ActorId} created API key {KeyId} ({Prefix}) for project {ProjectId}")]
    private static partial void LogKeyCreated(ILogger logger, Guid actorId, Guid keyId, string prefix, Guid projectId);

    [LoggerMessage(Level = LogLevel.Information, Message = "User {ActorId} revoked API key {KeyId} of project {ProjectId}")]
    private static partial void LogKeyRevoked(ILogger logger, Guid actorId, Guid keyId, Guid projectId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "User {ActorId} deleted project {ProjectId}; its telemetry is being removed")]
    private static partial void LogProjectDeleted(ILogger logger, Guid actorId, Guid projectId);
}
