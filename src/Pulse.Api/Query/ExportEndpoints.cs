using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Pulse.Api.Auth;
using Pulse.Api.Management;
using Pulse.Data;
using Pulse.Data.Audit;
using Pulse.Data.Query;
using Pulse.Data.Redis;

namespace Pulse.Api.Query;

/// <summary>
/// <c>GET /v1/projects/{id}/export</c>: a project's traces with their spans as
/// JSON Lines, for analysis elsewhere or to leave Pulse (docs/decisions/0031).
/// Any member may export what they can already read; each export is recorded
/// in the organisation's audit log.
/// </summary>
internal static class ExportEndpoints
{
    public const string MediaType = "application/x-ndjson";

    /// <summary>Exports a user may start in a burst, and per minute after it.</summary>
    public const int ExportsPerMinute = 3;

    public static void Map(RouteGroupBuilder v1) =>
        v1.MapGet("/projects/{projectId:guid}/export", ExportAsync);

    private static async Task<IResult> ExportAsync(
        Guid projectId,
        HttpContext http,
        ClaimsPrincipal principal,
        PulseDbContext db,
        AuditLog audit,
        TraceExporter exporter,
        RedisRateLimiter limiter,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (TenantAccess.Deny(await TenantAccess.ProjectRoleAsync(db, principal, projectId, cancellationToken), ownerOnly: false) is { } denied)
        {
            return denied;
        }

        // A download is a plain GET, so another site could start one; it could not read the
        // file, but it would write to the audit log. Browsers say where a request comes from.
        if (http.Request.Headers["Sec-Fetch-Site"].ToString() is not ("" or "same-origin" or "none"))
        {
            return DashboardProblems.Result(DashboardProblems.ExportCrossSite());
        }

        var now = time.GetUtcNow();
        if (QueryInput.Export(http.Request.Query, now, out var request) is { } invalid)
        {
            return invalid;
        }

        var userId = DashboardClaims.SignedInUserId(principal);
        var bucket = new RateLimitBucket($"export:user:{userId:N}", ExportsPerMinute, ExportsPerMinute / 60.0);
        if (await limiter.TryAcquireAsync([bucket]) is { } wait)
        {
            http.Response.Headers.RetryAfter = Math.Max(1, (int)Math.Ceiling(wait.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
            return DashboardProblems.Result(RateLimited());
        }

        var slug = await db.Projects.Where(p => p.Id == projectId).Select(p => p.Slug).SingleAsync(cancellationToken);
        await audit.InTransactionAsync(
            () => audit.AppendForProjectAsync(
                projectId,
                AuditActor.User(userId),
                AuditEvents.DataExported(projectId, request.Filter, request.Content, continued: request.After is not null),
                cancellationToken),
            cancellationToken);

        // From here the body streams; a failure part-way ends the file without its last newline.
        var window = request.Filter.Window;
        var file = string.Create(CultureInfo.InvariantCulture, $"pulse-{slug}-{window.From.UtcDateTime:yyyyMMdd'T'HHmm}-{window.To.UtcDateTime:yyyyMMdd'T'HHmm}.jsonl");
        http.Response.StatusCode = StatusCodes.Status200OK;
        http.Response.ContentType = MediaType + "; charset=utf-8";
        http.Response.Headers.ContentDisposition = $"attachment; filename=\"{file}\"";
        http.Response.Headers.CacheControl = "no-store";
        await exporter.WriteAsync(projectId, request.Filter, request.After, request.Content, http.Response.Body, TraceExporter.MaxTraces, cancellationToken);
        return Results.Empty;
    }

    private static ProblemDetails RateLimited() => DashboardProblems.Create(
        StatusCodes.Status429TooManyRequests,
        "rate_limited",
        "Too many exports.",
        "Wait for the time in Retry-After before starting another export.");
}
