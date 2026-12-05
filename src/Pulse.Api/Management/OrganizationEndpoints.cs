using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Pulse.Api.Auth;
using Pulse.Core.Tenancy;
using Pulse.Data;
using Pulse.Data.Audit;
using Pulse.Data.Entities;
using Pulse.Data.Tenancy;

namespace Pulse.Api.Management;

/// <summary>Organisations and their members.</summary>
internal static partial class OrganizationEndpoints
{
    /// <summary>Organisations one user can belong to.</summary>
    public const int MaxOrganizationsPerUser = 20;

    public static void Map(RouteGroupBuilder v1)
    {
        v1.MapPost("/organizations", CreateAsync);
        v1.MapPatch("/organizations/{organizationId:guid}", RenameAsync);
        v1.MapGet("/organizations/{organizationId:guid}/members", ListMembersAsync);
        v1.MapPost("/organizations/{organizationId:guid}/members", AddMemberAsync);
        v1.MapPatch("/organizations/{organizationId:guid}/members/{userId:guid}", ChangeRoleAsync);
        v1.MapDelete("/organizations/{organizationId:guid}/members/{userId:guid}", RemoveMemberAsync);
    }

    private static async Task<IResult> CreateAsync(
        NameRequest? body, ClaimsPrincipal principal, PulseDbContext db, AuditLog audit, TimeProvider time, CancellationToken cancellationToken)
    {
        if (!Input.TryName(body?.Name, out var name))
        {
            return InvalidName();
        }

        var userId = DashboardClaims.SignedInUserId(principal);
        if (await db.Memberships.CountAsync(m => m.UserId == userId, cancellationToken) >= MaxOrganizationsPerUser)
        {
            return DashboardProblems.Result(DashboardProblems.LimitReached("organisations per user", MaxOrganizationsPerUser));
        }

        var now = time.GetUtcNow();
        var organization = new Organization { Id = Guid.CreateVersion7(), Name = name, CreatedAt = now };
        db.Organizations.Add(organization);
        db.Memberships.Add(new Membership { OrganizationId = organization.Id, UserId = userId, Role = MembershipRole.Owner, CreatedAt = now });
        await audit.InTransactionAsync(async () =>
        {
            await db.SaveChangesAsync(cancellationToken);
            return await audit.AppendAsync(organization.Id, AuditActor.User(userId), AuditEvents.OrganizationCreated(organization), cancellationToken);
        }, cancellationToken);

        return TypedResults.Created(
            (string?)null,
            new OrganizationView(organization.Id, organization.Name, Input.RoleName(MembershipRole.Owner), organization.CreatedAt));
    }

    private static async Task<IResult> RenameAsync(
        Guid organizationId, NameRequest? body, ClaimsPrincipal principal, PulseDbContext db, AuditLog audit, CancellationToken cancellationToken)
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

        var organization = await db.Organizations.SingleAsync(o => o.Id == organizationId, cancellationToken);
        var previousName = organization.Name;
        if (!string.Equals(previousName, name, StringComparison.Ordinal))
        {
            organization.Name = name;
            await audit.InTransactionAsync(async () =>
            {
                await db.SaveChangesAsync(cancellationToken);
                var actor = AuditActor.User(DashboardClaims.SignedInUserId(principal));
                return await audit.AppendAsync(organizationId, actor, AuditEvents.OrganizationRenamed(previousName, name), cancellationToken);
            }, cancellationToken);
        }

        return TypedResults.Ok(new OrganizationView(organization.Id, organization.Name, Input.RoleName(role!.Value), organization.CreatedAt));
    }

    private static async Task<IResult> ListMembersAsync(
        Guid organizationId, ClaimsPrincipal principal, PulseDbContext db, CancellationToken cancellationToken)
    {
        var role = await TenantAccess.RoleAsync(db, principal, organizationId, cancellationToken);
        if (TenantAccess.Deny(role, ownerOnly: false) is { } denied)
        {
            return denied;
        }

        var members = await MembersQuery(db, organizationId).ToListAsync(cancellationToken);
        return TypedResults.Ok(members.Select(ToView).ToList());
    }

    private static async Task<IResult> AddMemberAsync(
        Guid organizationId,
        AddMemberRequest? body,
        ClaimsPrincipal principal,
        PulseDbContext db,
        MembershipEditor editor,
        ILogger<ManagementLog> logger,
        CancellationToken cancellationToken)
    {
        var role = await TenantAccess.RoleAsync(db, principal, organizationId, cancellationToken);
        if (TenantAccess.Deny(role, ownerOnly: true) is { } denied)
        {
            return denied;
        }

        if (!Input.TryLogin(body?.Login, out var login))
        {
            return DashboardProblems.Result(DashboardProblems.ValidationFailed("login", "A GitHub login: letters, digits, '-' or '_', at most 39 characters."));
        }

        var newRole = MembershipRole.Member;
        if (body!.Role is not null && !Input.TryRole(body.Role, out newRole))
        {
            return InvalidRole();
        }

        // Logins are unique on GitHub but can change hands; a login that matches two
        // Pulse users (one of them renamed since their last sign-in) is refused.
        var lowered = login.ToLowerInvariant();
#pragma warning disable CA1862 // EF Core translates ToLower() to SQL lower(); string.Equals with a comparison is not translatable
        var candidates = await db.Users.AsNoTracking()
            .Where(u => u.Login.ToLower() == lowered)
#pragma warning restore CA1862
            .Select(u => u.Id)
            .Take(2)
            .ToListAsync(cancellationToken);
        if (candidates.Count != 1)
        {
            return DashboardProblems.Result(DashboardProblems.UserNotFound());
        }

        var userId = candidates[0];
        var actorId = DashboardClaims.SignedInUserId(principal);
        var change = await editor.AddAsync(organizationId, userId, newRole, AuditActor.User(actorId), cancellationToken);
        if (change != MembershipChange.Done)
        {
            return Problem(change);
        }

        LogMemberAdded(logger, actorId, userId, organizationId, newRole);
        var member = await MembersQuery(db, organizationId, userId).SingleAsync(cancellationToken);
        return TypedResults.Created((string?)null, ToView(member));
    }

    private static async Task<IResult> ChangeRoleAsync(
        Guid organizationId,
        Guid userId,
        RoleRequest? body,
        ClaimsPrincipal principal,
        PulseDbContext db,
        MembershipEditor editor,
        ILogger<ManagementLog> logger,
        CancellationToken cancellationToken)
    {
        var role = await TenantAccess.RoleAsync(db, principal, organizationId, cancellationToken);
        if (TenantAccess.Deny(role, ownerOnly: true) is { } denied)
        {
            return denied;
        }

        if (!Input.TryRole(body?.Role, out var newRole))
        {
            return InvalidRole();
        }

        var actorId = DashboardClaims.SignedInUserId(principal);
        var change = await editor.ChangeRoleAsync(organizationId, userId, newRole, AuditActor.User(actorId), cancellationToken);
        if (change != MembershipChange.Done)
        {
            return Problem(change);
        }

        LogRoleChanged(logger, actorId, userId, organizationId, newRole);
        var member = await MembersQuery(db, organizationId, userId).SingleAsync(cancellationToken);
        return TypedResults.Ok(ToView(member));
    }

    /// <summary>Owners remove anyone; every member can leave.</summary>
    private static async Task<IResult> RemoveMemberAsync(
        Guid organizationId,
        Guid userId,
        ClaimsPrincipal principal,
        PulseDbContext db,
        MembershipEditor editor,
        ILogger<ManagementLog> logger,
        CancellationToken cancellationToken)
    {
        var self = DashboardClaims.SignedInUserId(principal);
        var role = await TenantAccess.RoleAsync(db, principal, organizationId, cancellationToken);
        if (TenantAccess.Deny(role, ownerOnly: userId != self) is { } denied)
        {
            return denied;
        }

        var change = await editor.RemoveAsync(organizationId, userId, AuditActor.User(self), cancellationToken);
        if (change != MembershipChange.Done)
        {
            return Problem(change);
        }

        LogMemberRemoved(logger, self, userId, organizationId);
        return TypedResults.NoContent();
    }

    private static IQueryable<MemberRow> MembersQuery(PulseDbContext db, Guid organizationId, Guid? userId = null) =>
        from membership in db.Memberships.AsNoTracking()
        join user in db.Users.AsNoTracking() on membership.UserId equals user.Id
        where membership.OrganizationId == organizationId && (userId == null || membership.UserId == userId)
        orderby membership.Role descending, user.Login, user.Id // owners first
        select new MemberRow(user.Id, user.Login, user.Name, user.AvatarUrl, membership.Role, membership.CreatedAt);

    private static MemberView ToView(MemberRow row) =>
        new(row.UserId, row.Login, row.Name, row.AvatarUrl, Input.RoleName(row.Role), row.JoinedAt);

    private static IResult Problem(MembershipChange change) => DashboardProblems.Result(change switch
    {
        MembershipChange.AlreadyMember => DashboardProblems.AlreadyMember(),
        MembershipChange.LastOwner => DashboardProblems.LastOwner(),
        MembershipChange.LimitReached => DashboardProblems.LimitReached("members per organisation", MembershipEditor.MaxMembers),
        _ => DashboardProblems.NotFound(),
    });

    private static IResult InvalidName() =>
        DashboardProblems.Result(DashboardProblems.ValidationFailed("name", $"1 to {Input.MaxNameLength} characters, without control characters."));

    private static IResult InvalidRole() =>
        DashboardProblems.Result(DashboardProblems.ValidationFailed("role", "Either \"owner\" or \"member\"."));

    [LoggerMessage(Level = LogLevel.Information, Message = "User {ActorId} added user {UserId} to organisation {OrganizationId} as {Role}")]
    private static partial void LogMemberAdded(ILogger logger, Guid actorId, Guid userId, Guid organizationId, MembershipRole role);

    [LoggerMessage(Level = LogLevel.Information, Message = "User {ActorId} made user {UserId} {Role} of organisation {OrganizationId}")]
    private static partial void LogRoleChanged(ILogger logger, Guid actorId, Guid userId, Guid organizationId, MembershipRole role);

    [LoggerMessage(Level = LogLevel.Information, Message = "User {ActorId} removed user {UserId} from organisation {OrganizationId}")]
    private static partial void LogMemberRemoved(ILogger logger, Guid actorId, Guid userId, Guid organizationId);

    private sealed record MemberRow(Guid UserId, string Login, string? Name, string? AvatarUrl, MembershipRole Role, DateTimeOffset JoinedAt);
}
