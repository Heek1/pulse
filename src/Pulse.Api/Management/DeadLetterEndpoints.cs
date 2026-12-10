using System.Globalization;
using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Pulse.Api.Auth;
using Pulse.Api.Ingest;
using Pulse.Core.Ingest;
using Pulse.Data;
using Pulse.Data.Audit;
using Pulse.Data.Redis;

namespace Pulse.Api.Management;

/// <summary>
/// A project's dead letters: what Pulse accepted but could not store
/// (docs/decisions/0041). Members list them without their content; owners send
/// them back to the ingest stream or delete them. A retry goes through the same
/// backpressure as ingest, so a full stream answers <c>429</c> and nothing is lost.
/// </summary>
internal static class DeadLetterEndpoints
{
    public static void Map(RouteGroupBuilder v1)
    {
        v1.MapGet("/projects/{projectId:guid}/dead-letters", ListAsync);
        v1.MapPost("/projects/{projectId:guid}/dead-letters/retry", RetryAllAsync);
        v1.MapDelete("/projects/{projectId:guid}/dead-letters", DeleteAllAsync);
        v1.MapPost("/projects/{projectId:guid}/dead-letters/{deadLetterId:guid}/retry", RetryAsync);
        v1.MapDelete("/projects/{projectId:guid}/dead-letters/{deadLetterId:guid}", DeleteAsync);
    }

    /// <summary>Newest first, <see cref="DeadLetters.PageSize"/> at a time; <c>before</c> is the last id of the previous page.</summary>
    private static async Task<IResult> ListAsync(
        Guid projectId,
        string? before,
        ClaimsPrincipal principal,
        PulseDbContext db,
        CancellationToken cancellationToken)
    {
        if (TenantAccess.Deny(await TenantAccess.ProjectRoleAsync(db, principal, projectId, cancellationToken), ownerOnly: false) is { } denied)
        {
            return denied;
        }

        var letters = db.DeadLetters.AsNoTracking().Where(d => d.ProjectId == projectId);
        if (before is not null)
        {
            if (!Guid.TryParse(before, CultureInfo.InvariantCulture, out var after))
            {
                return DashboardProblems.Result(DashboardProblems.ValidationFailed("before", "The id of the last dead letter on the previous page."));
            }

            // PostgreSQL orders uuids byte by byte, which for version 7 ids is the order they were made in.
            letters = db.DeadLetters.FromSql($"SELECT * FROM dead_letters WHERE project_id = {projectId} AND id < {after}").AsNoTracking();
        }

        var page = await letters
            .OrderByDescending(d => d.Id)
            .Take(DeadLetters.PageSize + 1)
            .Select(d => new DeadLetterView(d.Id, d.FailedAt, d.ReceivedAt, d.ExpiresAt, d.Error, d.Failures, d.Spans, d.Traces, d.SpanNames))
            .ToListAsync(cancellationToken);
        var total = await db.DeadLetters.CountAsync(d => d.ProjectId == projectId, cancellationToken);
        var overflow = await db.DeadLetterOverflows.AsNoTracking()
            .Where(o => o.ProjectId == projectId)
            .Select(o => new { o.Count, o.LastAt })
            .SingleOrDefaultAsync(cancellationToken);

        var more = page.Count > DeadLetters.PageSize;
        var items = more ? page[..DeadLetters.PageSize] : page;
        return TypedResults.Ok(new DeadLettersResponse(
            items,
            more ? items[^1].Id.ToString() : null,
            total,
            overflow?.Count ?? 0,
            overflow?.LastAt,
            DeadLetters.MaxPerProject));
    }

    /// <summary>Sends one dead letter back to the ingest stream, then forgets it.</summary>
    private static async Task<IResult> RetryAsync(
        Guid projectId,
        Guid deadLetterId,
        ClaimsPrincipal principal,
        PulseDbContext db,
        AuditLog audit,
        SpanStreamProducer stream,
        IOptions<IngestOptions> options,
        HttpContext http,
        CancellationToken cancellationToken)
    {
        if (TenantAccess.Deny(await TenantAccess.ProjectRoleAsync(db, principal, projectId, cancellationToken), ownerOnly: true) is { } denied)
        {
            return denied;
        }

        var letter = await db.DeadLetters.AsNoTracking()
            .Where(d => d.Id == deadLetterId && d.ProjectId == projectId)
            .Select(d => new { d.Id, d.Body, d.Spans })
            .SingleOrDefaultAsync(cancellationToken);
        if (letter is null)
        {
            return DashboardProblems.Result(DashboardProblems.NotFound());
        }

        var settings = options.Value;
        if (await stream.TryAppendAsync(projectId, letter.Body, settings.MaxBacklog) is null)
        {
            return Busy(http, settings);
        }

        await ForgetAsync(db, audit, principal, projectId, [letter.Id], letter.Spans, cancellationToken);
        return TypedResults.Accepted((string?)null, new DeadLettersRetried(1, await CountAsync(db, projectId, cancellationToken)));
    }

    /// <summary>
    /// Sends every dead letter there is now back to the ingest stream, oldest first,
    /// and stops when the stream is full; those not sent stay. Dead letters that a
    /// retried entry turns into again are newer, so they are not sent twice.
    /// </summary>
    private static async Task<IResult> RetryAllAsync(
        Guid projectId,
        ClaimsPrincipal principal,
        PulseDbContext db,
        AuditLog audit,
        SpanStreamProducer stream,
        IOptions<IngestOptions> options,
        HttpContext http,
        CancellationToken cancellationToken)
    {
        if (TenantAccess.Deny(await TenantAccess.ProjectRoleAsync(db, principal, projectId, cancellationToken), ownerOnly: true) is { } denied)
        {
            return denied;
        }

        var newest = await db.DeadLetters.Where(d => d.ProjectId == projectId)
            .OrderByDescending(d => d.Id)
            .Select(d => (Guid?)d.Id)
            .FirstOrDefaultAsync(cancellationToken);
        if (newest is not { } last)
        {
            return TypedResults.Accepted((string?)null, new DeadLettersRetried(0, 0));
        }

        var settings = options.Value;
        var sent = new List<Guid>();
        var spans = 0;
        var after = Guid.Empty;
        var busy = false;
        while (!busy)
        {
            var page = await db.DeadLetters
                .FromSql($"SELECT * FROM dead_letters WHERE project_id = {projectId} AND id > {after} AND id <= {last}")
                .AsNoTracking()
                .OrderBy(d => d.Id)
                .Take(DeadLetters.PageSize)
                .Select(d => new { d.Id, d.Body, d.Spans })
                .ToListAsync(cancellationToken);
            if (page.Count == 0)
            {
                break;
            }

            foreach (var letter in page)
            {
                if (await stream.TryAppendAsync(projectId, letter.Body, settings.MaxBacklog) is null)
                {
                    busy = true;
                    break;
                }

                sent.Add(letter.Id);
                spans += letter.Spans;
            }

            after = page[^1].Id;
        }

        if (sent.Count == 0)
        {
            return Busy(http, settings);
        }

        await ForgetAsync(db, audit, principal, projectId, sent, spans, cancellationToken);
        return TypedResults.Accepted((string?)null, new DeadLettersRetried(sent.Count, await CountAsync(db, projectId, cancellationToken)));
    }

    private static async Task<IResult> DeleteAsync(
        Guid projectId,
        Guid deadLetterId,
        ClaimsPrincipal principal,
        PulseDbContext db,
        AuditLog audit,
        CancellationToken cancellationToken)
    {
        if (TenantAccess.Deny(await TenantAccess.ProjectRoleAsync(db, principal, projectId, cancellationToken), ownerOnly: true) is { } denied)
        {
            return denied;
        }

        var actor = AuditActor.User(DashboardClaims.SignedInUserId(principal));
        await audit.InTransactionAsync(async () =>
        {
            var removed = await db.DeadLetters.Where(d => d.Id == deadLetterId && d.ProjectId == projectId).ExecuteDeleteAsync(cancellationToken);
            if (removed > 0)
            {
                await audit.AppendForProjectAsync(projectId, actor, AuditEvents.DeadLettersDeleted(projectId, removed, 0), cancellationToken);
            }

            return removed;
        }, cancellationToken);

        return TypedResults.NoContent();
    }

    /// <summary>Deletes every dead letter of the project, and the count of those that were not kept.</summary>
    private static async Task<IResult> DeleteAllAsync(
        Guid projectId,
        ClaimsPrincipal principal,
        PulseDbContext db,
        AuditLog audit,
        CancellationToken cancellationToken)
    {
        if (TenantAccess.Deny(await TenantAccess.ProjectRoleAsync(db, principal, projectId, cancellationToken), ownerOnly: true) is { } denied)
        {
            return denied;
        }

        var actor = AuditActor.User(DashboardClaims.SignedInUserId(principal));
        await audit.InTransactionAsync(async () =>
        {
            var notKept = await db.DeadLetterOverflows.Where(o => o.ProjectId == projectId).Select(o => o.Count).SingleOrDefaultAsync(cancellationToken);
            var removed = await db.DeadLetters.Where(d => d.ProjectId == projectId).ExecuteDeleteAsync(cancellationToken);
            await db.DeadLetterOverflows.Where(o => o.ProjectId == projectId).ExecuteDeleteAsync(cancellationToken);
            if (removed > 0 || notKept > 0)
            {
                await audit.AppendForProjectAsync(projectId, actor, AuditEvents.DeadLettersDeleted(projectId, removed, notKept), cancellationToken);
            }

            return removed;
        }, cancellationToken);

        return TypedResults.NoContent();
    }

    /// <summary>
    /// Deletes dead letters that are back on the ingest stream and records it. A
    /// row another owner removed first is not counted twice; its entry may then
    /// be on the stream twice, which the batch writer stores once.
    /// </summary>
    private static async Task ForgetAsync(
        PulseDbContext db,
        AuditLog audit,
        ClaimsPrincipal principal,
        Guid projectId,
        List<Guid> ids,
        int spans,
        CancellationToken cancellationToken)
    {
        var actor = AuditActor.User(DashboardClaims.SignedInUserId(principal));
        await audit.InTransactionAsync(async () =>
        {
            var removed = await db.DeadLetters.Where(d => d.ProjectId == projectId && ids.Contains(d.Id)).ExecuteDeleteAsync(cancellationToken);
            if (removed > 0)
            {
                await audit.AppendForProjectAsync(projectId, actor, AuditEvents.DeadLettersRetried(projectId, removed, spans), cancellationToken);
            }

            return removed;
        }, cancellationToken);
    }

    private static Task<int> CountAsync(PulseDbContext db, Guid projectId, CancellationToken cancellationToken) =>
        db.DeadLetters.CountAsync(d => d.ProjectId == projectId, cancellationToken);

    private static IResult Busy(HttpContext http, IngestOptions settings)
    {
        http.Response.Headers.RetryAfter = settings.BackpressureRetryAfterSeconds.ToString(CultureInfo.InvariantCulture);
        return DashboardProblems.Result(DashboardProblems.IngestBusy());
    }
}
