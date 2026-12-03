using Microsoft.AspNetCore.Mvc;

namespace Pulse.Api.Auth;

/// <summary>
/// RFC 9457 problem responses of the dashboard API, each with a stable
/// <c>code</c> documented in <c>docs/api/dashboard.md</c>.
/// </summary>
internal static class DashboardProblems
{
    private const string DocsBase = "https://github.com/Heek1/pulse/blob/main/docs/api/dashboard.md#";

    public static ProblemDetails Create(int status, string code, string title, string detail) => new()
    {
        Status = status,
        Type = DocsBase + code,
        Title = title,
        Detail = detail,
        Extensions = { ["code"] = code },
    };

    public static IResult Result(ProblemDetails problem) => TypedResults.Problem(problem);

    /// <summary>Writes the problem directly (for authentication challenges).</summary>
    public static async Task WriteAsync(HttpContext http, ProblemDetails problem)
    {
        http.Response.StatusCode = problem.Status ?? StatusCodes.Status500InternalServerError;
        var service = http.RequestServices.GetRequiredService<IProblemDetailsService>();
        await service.WriteAsync(new ProblemDetailsContext { HttpContext = http, ProblemDetails = problem });
    }

    public static ProblemDetails NotSignedIn() => Create(
        StatusCodes.Status401Unauthorized,
        "not_signed_in",
        "Sign-in required.",
        "Sign in to the dashboard with GitHub; the session may have expired or been signed out.");

    public static ProblemDetails Forbidden() => Create(
        StatusCodes.Status403Forbidden,
        "forbidden",
        "Not allowed.",
        "Your role in this organisation does not allow this action.");

    public static ProblemDetails CsrfRejected() => Create(
        StatusCodes.Status403Forbidden,
        "csrf_rejected",
        "Request refused.",
        "Changes must come from the dashboard itself, with the X-CSRF-Token header from GET /auth/csrf.");

    public static ProblemDetails GitHubDisabled() => Create(
        StatusCodes.Status404NotFound,
        "github_sign_in_disabled",
        "GitHub sign-in is not configured.",
        "Set Pulse:Auth:GitHub:ClientId, ClientSecret and Pulse:Auth:PublicUrl to enable it.");
}
