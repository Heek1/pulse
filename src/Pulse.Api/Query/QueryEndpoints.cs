using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Pulse.Api.Auth;
using Pulse.Api.Management;
using Pulse.Core.Ingest;
using Pulse.Core.Query;
using Pulse.Core.Simulation;
using Pulse.Data;
using Pulse.Data.Evals;
using Pulse.Data.Ingest;
using Pulse.Data.Query;

namespace Pulse.Api.Query;

/// <summary>
/// Read endpoints for traces and their totals, sessions, users, errors, model, prompt, feedback and Privacy Shield
/// metrics, and the Model Swap Simulator (docs/api/dashboard.md). Every member of the project's organisation may
/// read; anyone else gets <c>404 not_found</c> before any parameter is looked at.
/// The price list is the same for every signed-in user.
/// </summary>
internal static class QueryEndpoints
{
    public static void Map(RouteGroupBuilder v1)
    {
        v1.MapGet("/projects/{projectId:guid}/traces", ListTracesAsync);
        v1.MapGet("/projects/{projectId:guid}/traces/summary", SummarizeTracesAsync);
        v1.MapGet("/projects/{projectId:guid}/traces/{traceId}", GetTraceAsync);
        v1.MapGet("/projects/{projectId:guid}/traces/{traceId}/spans/{spanId}", GetSpanContentAsync);
        v1.MapGet("/projects/{projectId:guid}/sessions", ListSessionsAsync);
        v1.MapGet("/projects/{projectId:guid}/sessions/summary", SummarizeSessionsAsync);
        v1.MapGet("/projects/{projectId:guid}/sessions/turns", SessionTurnsAsync);
        v1.MapGet("/projects/{projectId:guid}/users", ListUsersAsync);
        v1.MapGet("/projects/{projectId:guid}/users/summary", SummarizeUsersAsync);
        v1.MapGet("/projects/{projectId:guid}/errors", ListErrorsAsync);
        v1.MapGet("/projects/{projectId:guid}/errors/{errorId}", GetErrorAsync);
        v1.MapGet("/projects/{projectId:guid}/metrics/models", ModelMetricsAsync);
        v1.MapGet("/projects/{projectId:guid}/metrics/privacy", PrivacyMetricsAsync);
        v1.MapGet("/projects/{projectId:guid}/metrics/feedback", FeedbackMetricsAsync);
        v1.MapGet("/projects/{projectId:guid}/prompts", ListPromptsAsync);
        v1.MapGet("/projects/{projectId:guid}/prompts/versions", PromptVersionsAsync);
        v1.MapGet("/projects/{projectId:guid}/simulations/model-swap", ModelSwapAsync);
        v1.MapGet("/prices", PricesAsync);
    }

    private static async Task<IResult> ListTracesAsync(
        Guid projectId,
        HttpRequest request,
        ClaimsPrincipal principal,
        PulseDbContext db,
        TraceReader traces,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (await DenyAsync(db, principal, projectId, cancellationToken) is { } denied)
        {
            return denied;
        }

        if (QueryInput.TraceList(request.Query, time.GetUtcNow(), out var list) is { } invalid)
        {
            return invalid;
        }

        var page = await traces.ListAsync(projectId, list.Filter, list.Order, list.After, list.Limit, cancellationToken);
        return TypedResults.Ok(new TraceListView([.. page.Items.Select(TraceView.From)], page.Next?.Encode()));
    }

    private static async Task<IResult> SummarizeTracesAsync(
        Guid projectId,
        HttpRequest request,
        ClaimsPrincipal principal,
        PulseDbContext db,
        TraceReader traces,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (await DenyAsync(db, principal, projectId, cancellationToken) is { } denied)
        {
            return denied;
        }

        if (QueryInput.Traces(request.Query, time.GetUtcNow(), out var filter) is { } invalid)
        {
            return invalid;
        }

        var totals = await traces.SummarizeAsync(projectId, filter, cancellationToken);
        return TypedResults.Ok(TraceTotalsView.Create(filter.Window, totals));
    }

    private static async Task<IResult> GetTraceAsync(
        Guid projectId,
        string traceId,
        HttpRequest request,
        ClaimsPrincipal principal,
        PulseDbContext db,
        TraceReader traces,
        EvalStore evals,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (await DenyAsync(db, principal, projectId, cancellationToken) is { } denied)
        {
            return denied;
        }

        if (!TraceIds.TryParseTraceId(traceId, out var id))
        {
            return NotFound();
        }

        if (QueryInput.TraceDays(request.Query, time.GetUtcNow(), out var days) is { } invalid)
        {
            return invalid;
        }

        var trace = await traces.GetAsync(projectId, id, days, cancellationToken);
        if (trace is null)
        {
            return NotFound();
        }

        var results = await evals.ForTraceAsync(projectId, id, days, cancellationToken);
        return TypedResults.Ok(new TraceDetailView(
            TraceView.From(trace.Trace),
            trace.Metadata,
            [.. trace.Spans.Select(SpanView.From)],
            trace.Truncated,
            [.. results.Select(SpanEvalView.From)]));
    }

    private static async Task<IResult> GetSpanContentAsync(
        Guid projectId,
        string traceId,
        string spanId,
        HttpRequest request,
        ClaimsPrincipal principal,
        PulseDbContext db,
        TraceReader traces,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (await DenyAsync(db, principal, projectId, cancellationToken) is { } denied)
        {
            return denied;
        }

        if (!TraceIds.TryParseTraceId(traceId, out var trace) || !TraceIds.TryParseSpanId(spanId, out var span))
        {
            return NotFound();
        }

        if (QueryInput.TraceDays(request.Query, time.GetUtcNow(), out var days) is { } invalid)
        {
            return invalid;
        }

        var content = await traces.GetSpanContentAsync(projectId, trace, span, days, cancellationToken);
        return content is null
            ? NotFound()
            : TypedResults.Ok(new SpanContentView(TraceIds.FormatSpanId(content.SpanId), content.Input, content.Output, content.Attributes));
    }

    private static async Task<IResult> ListSessionsAsync(
        Guid projectId,
        HttpRequest request,
        ClaimsPrincipal principal,
        PulseDbContext db,
        SessionReader sessions,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (await DenyAsync(db, principal, projectId, cancellationToken) is { } denied)
        {
            return denied;
        }

        if (QueryInput.SessionList(request.Query, time.GetUtcNow(), out var list) is { } invalid)
        {
            return invalid;
        }

        var page = await sessions.ListAsync(projectId, list.Filter, list.Order, list.After, list.Limit, cancellationToken);
        return TypedResults.Ok(new SessionListView([.. page.Items.Select(SessionView.From)], page.Next?.Encode()));
    }

    private static async Task<IResult> SummarizeSessionsAsync(
        Guid projectId,
        HttpRequest request,
        ClaimsPrincipal principal,
        PulseDbContext db,
        SessionReader sessions,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (await DenyAsync(db, principal, projectId, cancellationToken) is { } denied)
        {
            return denied;
        }

        if (QueryInput.Sessions(request.Query, time.GetUtcNow(), out var filter) is { } invalid)
        {
            return invalid;
        }

        var totals = await sessions.SummarizeAsync(projectId, filter, cancellationToken);
        return TypedResults.Ok(SessionTotalsView.Create(filter.Window, totals));
    }

    private static async Task<IResult> SessionTurnsAsync(
        Guid projectId,
        HttpRequest request,
        ClaimsPrincipal principal,
        PulseDbContext db,
        SessionReader sessions,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (await DenyAsync(db, principal, projectId, cancellationToken) is { } denied)
        {
            return denied;
        }

        if (QueryInput.SessionTurns(request.Query, time.GetUtcNow(), out var turns) is { } invalid)
        {
            return invalid;
        }

        var session = await sessions.ReadAsync(projectId, turns.SessionRef, turns.Window, turns.After, cancellationToken);
        return session is null ? NotFound() : TypedResults.Ok(SessionTurnsView.Create(session));
    }

    private static async Task<IResult> ListUsersAsync(
        Guid projectId,
        HttpRequest request,
        ClaimsPrincipal principal,
        PulseDbContext db,
        UserReader users,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (await DenyAsync(db, principal, projectId, cancellationToken) is { } denied)
        {
            return denied;
        }

        if (QueryInput.UserList(request.Query, time.GetUtcNow(), out var list) is { } invalid)
        {
            return invalid;
        }

        var page = await users.ListAsync(projectId, list.Filter, list.Order, list.After, list.Limit, cancellationToken);
        return TypedResults.Ok(new UserListView([.. page.Items.Select(UserView.From)], page.Next?.Encode()));
    }

    private static async Task<IResult> SummarizeUsersAsync(
        Guid projectId,
        HttpRequest request,
        ClaimsPrincipal principal,
        PulseDbContext db,
        UserReader users,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (await DenyAsync(db, principal, projectId, cancellationToken) is { } denied)
        {
            return denied;
        }

        if (QueryInput.Users(request.Query, time.GetUtcNow(), out var filter) is { } invalid)
        {
            return invalid;
        }

        var totals = await users.SummarizeAsync(projectId, filter, cancellationToken);
        return TypedResults.Ok(UserTotalsView.Create(filter.Window, totals));
    }

    private static async Task<IResult> ListErrorsAsync(
        Guid projectId,
        HttpRequest request,
        ClaimsPrincipal principal,
        PulseDbContext db,
        ErrorReader errors,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (await DenyAsync(db, principal, projectId, cancellationToken) is { } denied)
        {
            return denied;
        }

        var now = time.GetUtcNow();
        if (QueryInput.ErrorList(request.Query, now, out var list) is { } invalid)
        {
            return invalid;
        }

        var report = await errors.ReadAsync(projectId, list.Filter, list.Order, list.Interval, list.Limit, cancellationToken);
        return TypedResults.Ok(ErrorListView.Create(report, await KnowsNewAsync(db, projectId, list.Filter.Window, now, cancellationToken)));
    }

    /// <summary>One error in a window, with the latest times it happened; <c>404</c> when it did not happen in it.</summary>
    private static async Task<IResult> GetErrorAsync(
        Guid projectId,
        string errorId,
        HttpRequest request,
        ClaimsPrincipal principal,
        PulseDbContext db,
        ErrorReader errors,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (await DenyAsync(db, principal, projectId, cancellationToken) is { } denied)
        {
            return denied;
        }

        if (!Guid.TryParseExact(errorId, "N", out var fingerprint))
        {
            return NotFound();
        }

        var now = time.GetUtcNow();
        if (QueryInput.Metrics(request.Query, now, out var window, out var interval) is { } invalid)
        {
            return invalid;
        }

        var filter = new ErrorFilter { Window = window, Fingerprint = fingerprint };
        var report = await errors.ReadAsync(projectId, filter, ErrorOrder.Frequent, interval, 1, cancellationToken);
        if (report.Items.Count == 0)
        {
            return NotFound();
        }

        var occurrences = await errors.OccurrencesAsync(projectId, filter, QueryInput.DefaultPageSize, cancellationToken);
        return TypedResults.Ok(ErrorDetailView.Create(
            report, occurrences, await KnowsNewAsync(db, projectId, window, now, cancellationToken)));
    }

    /// <summary>
    /// Whether the project keeps traces from before the window, so that an error not
    /// among them is known to be new.
    /// </summary>
    private static async Task<bool> KnowsNewAsync(
        PulseDbContext db, Guid projectId, TimeWindow window, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var days = await db.Projects.Where(p => p.Id == projectId).Select(p => p.RetentionDays).SingleOrDefaultAsync(cancellationToken);
        return window.From > now.AddDays(-days);
    }

    private static async Task<IResult> ModelMetricsAsync(
        Guid projectId,
        HttpRequest request,
        ClaimsPrincipal principal,
        PulseDbContext db,
        ModelMetricsReader metrics,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (await DenyAsync(db, principal, projectId, cancellationToken) is { } denied)
        {
            return denied;
        }

        if (QueryInput.Metrics(request.Query, time.GetUtcNow(), out var window, out var interval) is { } invalid)
        {
            return invalid;
        }

        var report = await metrics.ReadAsync(projectId, window, interval, cancellationToken);
        return TypedResults.Ok(ModelMetricsView.Create(report));
    }

    private static async Task<IResult> PrivacyMetricsAsync(
        Guid projectId,
        HttpRequest request,
        ClaimsPrincipal principal,
        PulseDbContext db,
        PrivacyMetricsReader privacy,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (await DenyAsync(db, principal, projectId, cancellationToken) is { } denied)
        {
            return denied;
        }

        if (QueryInput.Privacy(request.Query, time.GetUtcNow(), out var window, out var interval) is { } invalid)
        {
            return invalid;
        }

        var report = await privacy.ReadAsync(projectId, window, interval, cancellationToken);
        return TypedResults.Ok(PrivacyMetricsView.Create(report));
    }

    private static async Task<IResult> FeedbackMetricsAsync(
        Guid projectId,
        HttpRequest request,
        ClaimsPrincipal principal,
        PulseDbContext db,
        FeedbackMetricsReader feedback,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (await DenyAsync(db, principal, projectId, cancellationToken) is { } denied)
        {
            return denied;
        }

        if (QueryInput.FeedbackMetrics(request.Query, time.GetUtcNow(), out var window, out var interval) is { } invalid)
        {
            return invalid;
        }

        return TypedResults.Ok(FeedbackMetricsView.Create(await feedback.ReadAsync(projectId, window, interval, cancellationToken)));
    }

    private static async Task<IResult> ListPromptsAsync(
        Guid projectId,
        HttpRequest request,
        ClaimsPrincipal principal,
        PulseDbContext db,
        PromptMetricsReader prompts,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (await DenyAsync(db, principal, projectId, cancellationToken) is { } denied)
        {
            return denied;
        }

        if (QueryInput.Prompts(request.Query, time.GetUtcNow(), out var window) is { } invalid)
        {
            return invalid;
        }

        return TypedResults.Ok(PromptListView.Create(await prompts.ListAsync(projectId, window, cancellationToken)));
    }

    private static async Task<IResult> PromptVersionsAsync(
        Guid projectId,
        HttpRequest request,
        ClaimsPrincipal principal,
        PulseDbContext db,
        PromptMetricsReader prompts,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (await DenyAsync(db, principal, projectId, cancellationToken) is { } denied)
        {
            return denied;
        }

        if (QueryInput.PromptVersions(request.Query, time.GetUtcNow(), out var name, out var window, out var interval) is { } invalid)
        {
            return invalid;
        }

        var report = await prompts.ReadAsync(projectId, name, window, interval, cancellationToken);
        return TypedResults.Ok(report is null ? PromptReportView.Empty(name, window, interval) : PromptReportView.Create(report));
    }

    private static async Task<IResult> ModelSwapAsync(
        Guid projectId,
        HttpRequest request,
        ClaimsPrincipal principal,
        PulseDbContext db,
        ModelSwapReader reader,
        PriceCatalog catalog,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (await DenyAsync(db, principal, projectId, cancellationToken) is { } denied)
        {
            return denied;
        }

        var now = time.GetUtcNow();
        if (QueryInput.ModelSwap(request.Query, now, out var swap) is { } invalid)
        {
            return invalid;
        }

        var prices = await catalog.GetAsync(cancellationToken);
        if (prices.Find(swap.TargetProvider, swap.TargetModel, now) is not { } target)
        {
            return QueryInput.UnknownModel();
        }

        var usage = await reader.ReadAsync(projectId, swap.Window, swap.Source, cancellationToken);
        return TypedResults.Ok(ModelSwapView.Create(swap.Window, swap.Source, ModelSwap.Simulate(target, swap.Source, usage, prices, now)));
    }

    private static async Task<IResult> PricesAsync(PriceCatalog catalog, TimeProvider time, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var prices = await catalog.GetAsync(cancellationToken);
        return TypedResults.Ok(new PriceListView(now, [.. prices.Current(now).Select(PriceView.From)]));
    }

    private static async Task<IResult?> DenyAsync(
        PulseDbContext db, ClaimsPrincipal principal, Guid projectId, CancellationToken cancellationToken) =>
        TenantAccess.Deny(await TenantAccess.ProjectRoleAsync(db, principal, projectId, cancellationToken), ownerOnly: false);

    private static IResult NotFound() => DashboardProblems.Result(DashboardProblems.NotFound());
}
