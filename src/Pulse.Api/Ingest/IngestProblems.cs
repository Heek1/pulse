using System.Globalization;
using Microsoft.AspNetCore.Mvc;

namespace Pulse.Api.Ingest;

/// <summary>
/// RFC 9457 problem responses with a stable machine-readable <c>code</c>
/// extension, documented in <c>docs/api/ingest.md</c>. SDKs branch on the code.
/// </summary>
internal static class IngestProblems
{
    private const string DocsBase = "https://github.com/Heek1/pulse/blob/main/docs/api/ingest.md#";

    public static ProblemDetails Create(int status, string code, string title, string detail) => new()
    {
        Status = status,
        Type = DocsBase + code,
        Title = title,
        Detail = detail,
        Extensions = { ["code"] = code },
    };

    /// <summary>Returns the problem as an endpoint result, setting <c>Retry-After</c> if given.</summary>
    public static IResult Result(HttpContext http, ProblemDetails problem, TimeSpan? retryAfter = null)
    {
        SetRetryAfter(http, retryAfter);
        return TypedResults.Problem(problem);
    }

    /// <summary>Writes the problem directly (for authentication challenges and exception handling).</summary>
    public static async Task WriteAsync(HttpContext http, ProblemDetails problem, TimeSpan? retryAfter = null)
    {
        SetRetryAfter(http, retryAfter);
        http.Response.StatusCode = problem.Status ?? StatusCodes.Status500InternalServerError;
        var service = http.RequestServices.GetRequiredService<IProblemDetailsService>();
        await service.WriteAsync(new ProblemDetailsContext { HttpContext = http, ProblemDetails = problem });
    }

    public static ProblemDetails Unauthorized(bool tokenPresented) => Create(
        StatusCodes.Status401Unauthorized,
        "unauthorized",
        "Authentication required.",
        tokenPresented
            ? "The API key is invalid or revoked."
            : "Send the project's API key as 'Authorization: Bearer pk_...'.");

    public static ProblemDetails TooManyAuthFailures() => Create(
        StatusCodes.Status429TooManyRequests,
        "too_many_auth_failures",
        "Too many failed authentications.",
        "This client sent too many invalid API keys; wait before retrying.");

    public static ProblemDetails RateLimited() => Create(
        StatusCodes.Status429TooManyRequests,
        "rate_limited",
        "Rate limit exceeded.",
        "Too many requests for this API key or client; retry after the indicated delay.");

    public static ProblemDetails Backpressure() => Create(
        StatusCodes.Status429TooManyRequests,
        "backpressure",
        "Ingest is catching up.",
        "Pulse is processing a backlog; keep the batch and retry after the indicated delay.");

    public static ProblemDetails UnsupportedMediaType(string detail) => Create(
        StatusCodes.Status415UnsupportedMediaType, "unsupported_media_type", "Unsupported media type.", detail);

    public static ProblemDetails PayloadTooLarge(int maxBytes) => Create(
        StatusCodes.Status413PayloadTooLarge,
        "payload_too_large",
        "Request body too large.",
        string.Create(CultureInfo.InvariantCulture, $"The body may be at most {maxBytes / 1024} KiB, before and after decompression."));

    public static ProblemDetails InvalidJson(string? path) => Create(
        StatusCodes.Status400BadRequest,
        "invalid_json",
        "Malformed request body.",
        path is null
            ? "The body is not valid JSON."
            : $"Unknown field or invalid value at '{path}'.");

    public static ProblemDetails InvalidGzip() => Create(
        StatusCodes.Status400BadRequest, "invalid_gzip", "Malformed request body.", "The body is not valid gzip.");

    /// <summary>A well-formed body that breaks a rule: each field with its problems.</summary>
    public static IResult Invalid(IEnumerable<KeyValuePair<string, string[]>> errors, string title, string detail) => TypedResults.ValidationProblem(
        errors.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal),
        detail: detail,
        title: title,
        type: DocsBase + "validation_failed",
        extensions: new Dictionary<string, object?>(StringComparer.Ordinal) { ["code"] = "validation_failed" });

    public static ProblemDetails Unavailable() => Create(
        StatusCodes.Status503ServiceUnavailable,
        "unavailable",
        "Temporarily unavailable.",
        "A Pulse data store is not reachable; retry shortly.");

    private static void SetRetryAfter(HttpContext http, TimeSpan? retryAfter)
    {
        if (retryAfter is { } delay)
        {
            var seconds = Math.Max(1, (int)Math.Ceiling(delay.TotalSeconds));
            http.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
        }
    }
}
