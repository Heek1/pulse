using System.Security.Claims;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Pulse.Data;

namespace Pulse.Api.Auth;

/// <summary>Sign-in, sign-out, CSRF token and the signed-in user (docs/api/dashboard.md).</summary>
internal static class AuthEndpoints
{
    private const int MaxReturnUrlLength = 2048;

    /// <summary>Maps the auth routes; every route in <paramref name="dashboard"/> is CSRF-protected.</summary>
    public static void Map(RouteGroupBuilder dashboard)
    {
        dashboard.MapGet("/auth/providers", (IOptions<DashboardAuthOptions> options) =>
            TypedResults.Ok(new AuthProviders(options.Value.GitHubEnabled)));

        dashboard.MapGet("/auth/github", (string? returnUrl, IOptions<DashboardAuthOptions> options) =>
            options.Value.GitHubEnabled
                ? Results.Challenge(new AuthenticationProperties { RedirectUri = LocalReturnUrl(returnUrl) }, [GitHubSignIn.SchemeName])
                : DashboardProblems.Result(DashboardProblems.GitHubDisabled()));

        // The session that authenticated this request is the one whose cookie was sent.
        dashboard.MapGet("/auth/csrf", (HttpContext http, IOptionsMonitor<SessionAuthenticationOptions> sessions) =>
                TypedResults.Ok(new CsrfToken(CsrfProtection.TokenFor(CsrfProtection.SessionToken(http, sessions)!))))
            .RequireAuthorization(AuthServiceCollectionExtensions.DashboardPolicy);

        dashboard.MapPost("/auth/sign-out", async (HttpContext http) =>
        {
            await http.SignOutAsync(SessionAuthenticationHandler.SchemeName);
            return TypedResults.NoContent();
        });

        dashboard.MapGet("/v1/me", GetMeAsync).RequireAuthorization(AuthServiceCollectionExtensions.DashboardPolicy);
    }

    /// <summary>
    /// A path on the dashboard to return to after sign-in; anything else (absolute
    /// or protocol-relative URLs, backslashes, control characters) becomes "/".
    /// </summary>
    internal static string LocalReturnUrl(string? url) =>
        url is { Length: > 0 and <= MaxReturnUrlLength }
        && url[0] == '/'
        && (url.Length == 1 || url[1] is not ('/' or '\\'))
        && !url.Contains('\\', StringComparison.Ordinal)
        && !url.Any(char.IsControl)
            ? url
            : "/";

    private static async Task<Results<Ok<Me>, ProblemHttpResult>> GetMeAsync(
        ClaimsPrincipal principal, PulseDbContext db, CancellationToken cancellationToken)
    {
        var userId = DashboardClaims.UserId(principal);
        var user = await db.Users.AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => new MeUser(u.Id, u.Login, u.Name, u.AvatarUrl))
            .SingleOrDefaultAsync(cancellationToken);
        if (user is null)
        {
            return TypedResults.Problem(DashboardProblems.NotSignedIn());
        }

        var organizations = await (
                from membership in db.Memberships.AsNoTracking()
                join organization in db.Organizations.AsNoTracking() on membership.OrganizationId equals organization.Id
                where membership.UserId == user.Id
                orderby organization.Name, organization.Id
                select new { organization.Id, organization.Name, membership.Role })
            .ToListAsync(cancellationToken);

        var organizationIds = organizations.Select(o => o.Id).ToList();
        var projects = (await db.Projects.AsNoTracking()
                .Where(p => organizationIds.Contains(p.OrganizationId))
                .OrderBy(p => p.Name).ThenBy(p => p.Id)
                .Select(p => new { p.OrganizationId, Project = new MeProject(p.Id, p.Name, p.Slug, p.RetentionDays) })
                .ToListAsync(cancellationToken))
            .ToLookup(p => p.OrganizationId, p => p.Project);

        return TypedResults.Ok(new Me(
            user,
            [.. organizations.Select(o => new MeOrganization(o.Id, o.Name, o.Role.ToString().ToLowerInvariant(), [.. projects[o.Id]]))]));
    }
}

internal sealed record AuthProviders([property: JsonPropertyName("github")] bool GitHub);

internal sealed record CsrfToken(string Token);

internal sealed record Me(MeUser User, IReadOnlyList<MeOrganization> Organizations);

internal sealed record MeUser(Guid Id, string Login, string? Name, string? AvatarUrl);

internal sealed record MeOrganization(Guid Id, string Name, string Role, IReadOnlyList<MeProject> Projects);

internal sealed record MeProject(Guid Id, string Name, string Slug, short RetentionDays);
