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

    /// <summary>An export requested by another site (decision 0031).</summary>
    public static ProblemDetails ExportCrossSite() => Create(
        StatusCodes.Status403Forbidden,
        "export_cross_site",
        "Request refused.",
        "Exports start from the dashboard's own pages, or from a client that sends the session cookie itself.");

    /// <summary>A live connection opened by another site (decision 0027).</summary>
    public static ProblemDetails LiveCrossSite() => Create(
        StatusCodes.Status403Forbidden,
        "live_cross_site",
        "Request refused.",
        "The live stream only opens from the dashboard's own pages.");

    /// <summary>Also for things that exist but belong to someone else, so ids reveal nothing.</summary>
    public static ProblemDetails NotFound() => Create(
        StatusCodes.Status404NotFound,
        "not_found",
        "Not found.",
        "It does not exist, or you are not a member of the organisation it belongs to.");

    public static ProblemDetails ValidationFailed(string field, string message)
    {
        var problem = Create(
            StatusCodes.Status400BadRequest,
            "validation_failed",
            "Invalid request.",
            $"{field}: {message}");
        problem.Extensions["errors"] = new Dictionary<string, string[]> { [field] = [message] };
        return problem;
    }

    public static ProblemDetails SlugTaken(string slug) => Create(
        StatusCodes.Status409Conflict,
        "slug_taken",
        "Slug already used.",
        $"Another project in this organisation already uses the slug '{slug}'.");

    public static ProblemDetails UserNotFound() => Create(
        StatusCodes.Status404NotFound,
        "user_not_found",
        "No such Pulse user.",
        "No one with this GitHub login has signed in to this Pulse instance. Ask them to sign in once, then add them.");

    public static ProblemDetails AlreadyMember() => Create(
        StatusCodes.Status409Conflict,
        "already_member",
        "Already a member.",
        "This user is already a member of the organisation.");

    public static ProblemDetails LastOwner() => Create(
        StatusCodes.Status409Conflict,
        "last_owner",
        "An owner is required.",
        "This is the organisation's only owner. Make someone else an owner first.");

    public static ProblemDetails LimitReached(string what, int limit) => Create(
        StatusCodes.Status409Conflict,
        "limit_reached",
        "Limit reached.",
        $"At most {limit} {what}.");

    public static ProblemDetails AlertTestsLimited(int perHour) => Create(
        StatusCodes.Status429TooManyRequests,
        "rate_limited",
        "Too many tests.",
        $"At most {perHour} tests per alert rule an hour. The deliveries list shows how the last ones went.");

    /// <summary>The ingest stream is full, so a retry sent nothing more (decision 0041); <c>Retry-After</c> says when to try again.</summary>
    public static ProblemDetails IngestBusy() => Create(
        StatusCodes.Status429TooManyRequests,
        "ingest_busy",
        "Pulse is busy.",
        "The ingest stream is full, so nothing more was sent. Try again in a minute; the rest are still here.");

    public static ProblemDetails GitHubDisabled() => Create(
        StatusCodes.Status404NotFound,
        "github_sign_in_disabled",
        "GitHub sign-in is not configured.",
        "Set Pulse:Auth:GitHub:ClientId, ClientSecret and Pulse:Auth:PublicUrl to enable it.");
}
