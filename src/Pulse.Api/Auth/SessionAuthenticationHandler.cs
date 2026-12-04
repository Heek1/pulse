using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using Pulse.Data.Sessions;

namespace Pulse.Api.Auth;

/// <summary>Cookie settings of the dashboard session scheme.</summary>
internal sealed class SessionAuthenticationOptions : AuthenticationSchemeOptions
{
    public string CookieName { get; set; } = "__Host-pulse-session";
}

/// <summary>Claims of a signed-in dashboard user.</summary>
internal static class DashboardClaims
{
    public const string Login = "pulse:login";

    public static Guid? UserId(ClaimsPrincipal user) =>
        Guid.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : null;

    /// <summary>The user id of an endpoint that requires the dashboard policy.</summary>
    public static Guid SignedInUserId(ClaimsPrincipal user) =>
        UserId(user) ?? throw new InvalidOperationException("The endpoint must require a signed-in dashboard user.");
}

/// <summary>
/// Dashboard sessions (decision 0015): the cookie carries a random token, the
/// session lives in PostgreSQL. Signing in always issues a new token and deletes
/// the one the browser presented; signing out deletes the session, so a copied
/// cookie stops working at once.
/// </summary>
internal sealed class SessionAuthenticationHandler(
    IOptionsMonitor<SessionAuthenticationOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    SessionStore sessions)
    : SignInAuthenticationHandler<SessionAuthenticationOptions>(options, logger, encoder)
{
    public const string SchemeName = "Session";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var token = Request.Cookies[Options.CookieName];
        if (string.IsNullOrEmpty(token))
        {
            return AuthenticateResult.NoResult();
        }

        var user = await sessions.FindAsync(token, Context.RequestAborted);
        if (user is null)
        {
            return AuthenticateResult.Fail("The session has expired or was signed out.");
        }

        var identity = new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, user.UserId.ToString()),
                new Claim(DashboardClaims.Login, user.Login),
            ],
            SchemeName,
            DashboardClaims.Login,
            roleType: null);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName));
    }

    protected override async Task HandleSignInAsync(ClaimsPrincipal user, AuthenticationProperties? properties)
    {
        var userId = DashboardClaims.UserId(user)
            ?? throw new InvalidOperationException("A dashboard sign-in needs the Pulse user id as its NameIdentifier claim.");
        var session = await sessions.CreateAsync(userId, Request.Cookies[Options.CookieName], Context.RequestAborted);
        Response.Cookies.Append(Options.CookieName, session.Token, CookieOptions(session.CookieExpiresAt));
    }

    protected override async Task HandleSignOutAsync(AuthenticationProperties? properties)
    {
        if (Request.Cookies[Options.CookieName] is { Length: > 0 } token)
        {
            await sessions.DeleteAsync(token, Context.RequestAborted);
        }

        Response.Cookies.Delete(Options.CookieName, CookieOptions(expires: null));
    }

    // API clients get problem JSON, never a redirect: the dashboard shows its own sign-in page.
    protected override Task HandleChallengeAsync(AuthenticationProperties properties) =>
        DashboardProblems.WriteAsync(Context, DashboardProblems.NotSignedIn());

    protected override Task HandleForbiddenAsync(AuthenticationProperties properties) =>
        DashboardProblems.WriteAsync(Context, DashboardProblems.Forbidden());

    private static CookieOptions CookieOptions(DateTimeOffset? expires) => new()
    {
        HttpOnly = true,
        Secure = true,
        SameSite = SameSiteMode.Lax,
        Path = "/",
        IsEssential = true,
        Expires = expires,
    };
}
