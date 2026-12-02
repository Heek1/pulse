using Microsoft.AspNetCore.Antiforgery;

namespace Pulse.Api.Auth;

/// <summary>
/// CSRF protection for every state-changing dashboard endpoint (decision 0015),
/// on top of <c>SameSite=Lax</c> cookies: a request is refused unless the
/// browser says it came from the dashboard itself (Fetch Metadata) and it carries
/// a valid antiforgery token in <see cref="HeaderName"/>.
/// </summary>
internal sealed class CsrfProtection(IAntiforgery antiforgery) : IEndpointFilter
{
    public const string HeaderName = "X-CSRF-Token";

    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);

        var http = context.HttpContext;
        if (!IsSafe(http.Request.Method) && !(IsSameOrigin(http.Request) && await antiforgery.IsRequestValidAsync(http)))
        {
            return DashboardProblems.Result(DashboardProblems.CsrfRejected());
        }

        return await next(context);
    }

    private static bool IsSafe(string method) =>
        HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method) || HttpMethods.IsTrace(method);

    // Browsers that send Fetch Metadata say where a request comes from; older ones rely on the token alone.
    private static bool IsSameOrigin(HttpRequest request) =>
        request.Headers["Sec-Fetch-Site"].ToString() is "" or "same-origin" or "none";
}
