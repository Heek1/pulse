using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Pulse.Api.Ask;
using Pulse.Api.Auth;
using Pulse.Api.Query;
using Pulse.Api.Replay;
using Pulse.Core.Tenancy;
using Pulse.Data;
using Pulse.Data.Entities;

namespace Pulse.Api.Management;

/// <summary>
/// Organisations, members, projects, API keys, budgets and (through
/// <see cref="QueryEndpoints"/>) traces and metrics for signed-in users
/// (docs/api/dashboard.md). Members read; owners change things. Anything outside
/// the user's organisations is reported as not found.
/// </summary>
internal static class ManagementEndpoints
{
    /// <summary>Management requests are small JSON documents.</summary>
    public const long MaxBodyBytes = 16 * 1024;

    public static void Map(RouteGroupBuilder dashboard)
    {
        var v1 = dashboard.MapGroup("/v1")
            .RequireAuthorization(AuthServiceCollectionExtensions.DashboardPolicy)
            .WithMetadata(new RequestSizeLimitAttribute(MaxBodyBytes));
        OrganizationEndpoints.Map(v1);
        AuditEndpoints.Map(v1);
        ProjectEndpoints.Map(v1);
        BudgetEndpoints.Map(v1);
        AlertEndpoints.Map(v1);
        EvaluatorEndpoints.Map(v1);
        AskEndpoints.Map(v1);
        QueryEndpoints.Map(v1);
        ExportEndpoints.Map(v1);
        ProviderKeyEndpoints.Map(v1);
        ReplayEndpoints.Map(v1);
        DeadLetterEndpoints.Map(v1);
    }
}

/// <summary>What the signed-in user may do in an organisation or project.</summary>
internal static class TenantAccess
{
    public static async Task<MembershipRole?> RoleAsync(
        PulseDbContext db, ClaimsPrincipal principal, Guid organizationId, CancellationToken cancellationToken)
    {
        var userId = DashboardClaims.SignedInUserId(principal);
        return await db.Memberships.AsNoTracking()
            .Where(m => m.OrganizationId == organizationId && m.UserId == userId)
            .Select(m => (MembershipRole?)m.Role)
            .SingleOrDefaultAsync(cancellationToken);
    }

    /// <summary>The user's role in the organisation that owns the project, or <c>null</c>.</summary>
    public static async Task<MembershipRole?> ProjectRoleAsync(
        PulseDbContext db, ClaimsPrincipal principal, Guid projectId, CancellationToken cancellationToken)
    {
        var userId = DashboardClaims.SignedInUserId(principal);
        return await (
                from project in db.Projects.AsNoTracking()
                join membership in db.Memberships.AsNoTracking() on project.OrganizationId equals membership.OrganizationId
                where project.Id == projectId && membership.UserId == userId
                select (MembershipRole?)membership.Role)
            .SingleOrDefaultAsync(cancellationToken);
    }

    public static async Task<ProjectAccess?> ProjectAsync(
        PulseDbContext db, ClaimsPrincipal principal, Guid projectId, CancellationToken cancellationToken)
    {
        var userId = DashboardClaims.SignedInUserId(principal);
        return await (
                from project in db.Projects
                join membership in db.Memberships on project.OrganizationId equals membership.OrganizationId
                where project.Id == projectId && membership.UserId == userId
                select new ProjectAccess(project, membership.Role))
            .SingleOrDefaultAsync(cancellationToken);
    }

    /// <summary>
    /// <c>null</c> when the role allows the action; otherwise the response:
    /// not found for non-members, forbidden for members where owners are required.
    /// </summary>
    public static IResult? Deny(MembershipRole? role, bool ownerOnly) =>
        role switch
        {
            null => DashboardProblems.Result(DashboardProblems.NotFound()),
            MembershipRole.Owner => null,
            _ when ownerOnly => DashboardProblems.Result(DashboardProblems.Forbidden()),
            _ => null,
        };
}

/// <summary>A project the signed-in user belongs to (tracked, so owners can update it).</summary>
internal sealed record ProjectAccess(Project Project, MembershipRole Role);

/// <summary>Log category of the management API.</summary>
internal sealed class ManagementLog;
