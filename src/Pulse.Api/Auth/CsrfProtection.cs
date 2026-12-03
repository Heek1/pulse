using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;

namespace Pulse.Api.Auth;

/// <summary>
/// CSRF protection for every state-changing dashboard endpoint (decision 0015),
/// on top of <c>SameSite=Lax</c> cookies: a request is refused unless the
/// browser says it came from the dashboard itself (Fetch Metadata) and it carries
/// the session's CSRF token in <see cref="HeaderName"/>.
/// </summary>
/// <remarks>
/// The token is an HMAC of the secret session token (the HMAC-based token
/// pattern), so it needs no cookie or storage of its own, belongs to one session
/// only, and changes at every sign-in. Another site can neither read the
/// <c>HttpOnly</c> session cookie nor the token derived from it.
/// </remarks>
internal sealed class CsrfProtection(IOptionsMonitor<SessionAuthenticationOptions> sessions) : IEndpointFilter
{
    public const string HeaderName = "X-CSRF-Token";

    private static readonly byte[] Purpose = "pulse/csrf-token/v1"u8.ToArray();

    /// <summary>The CSRF token of the session whose cookie holds <paramref name="sessionToken"/>.</summary>
    public static string TokenFor(string sessionToken) =>
        Base64Url.EncodeToString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(sessionToken), Purpose));

    /// <summary>The session token the browser presented, if any.</summary>
    public static string? SessionToken(HttpContext http, IOptionsMonitor<SessionAuthenticationOptions> sessions) =>
        http.Request.Cookies[sessions.Get(SessionAuthenticationHandler.SchemeName).CookieName] is { Length: > 0 } token ? token : null;

    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);

        var http = context.HttpContext;
        if (!IsSafe(http.Request.Method) && !(IsSameOrigin(http.Request) && HasValidToken(http)))
        {
            return DashboardProblems.Result(DashboardProblems.CsrfRejected());
        }

        return await next(context);
    }

    private bool HasValidToken(HttpContext http)
    {
        var session = SessionToken(http, sessions);
        var presented = http.Request.Headers[HeaderName].ToString();
        return session is not null
            && presented.Length > 0
            && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(TokenFor(session)), Encoding.UTF8.GetBytes(presented));
    }

    private static bool IsSafe(string method) =>
        HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method) || HttpMethods.IsTrace(method);

    // Browsers that send Fetch Metadata say where a request comes from; older ones rely on the token alone.
    private static bool IsSameOrigin(HttpRequest request) =>
        request.Headers["Sec-Fetch-Site"].ToString() is "" or "same-origin" or "none";
}
