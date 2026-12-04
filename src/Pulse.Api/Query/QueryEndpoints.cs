using System.Security.Claims;
using Pulse.Api.Auth;
using Pulse.Api.Management;
using Pulse.Core.Ingest;
using Pulse.Data;
using Pulse.Data.Query;

namespace Pulse.Api.Query;

/// <summary>
/// Read endpoints for traces and model metrics (docs/api/dashboard.md). Every
/// member of the project's organisation may read; anyone else gets
/// <c>404 not_found</c> before any parameter is looked at.
/// </summary>
internal static class QueryEndpoints
{
    public static void Map(RouteGroupBuilder v1)
    {
        v1.MapGet("/projects/{projectId:guid}/traces", ListTracesAsync);
        v1.MapGet("/projects/{projectId:guid}/traces/{traceId}", GetTraceAsync);
        v1.MapGet("/projects/{projectId:guid}/traces/{traceId}/spans/{spanId}", GetSpanContentAsync);
        v1.MapGet("/projects/{projectId:guid}/metrics/models", ModelMetricsAsync);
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

        var page = await traces.ListAsync(projectId, list.Filter, list.After, list.Limit, cancellationToken);
        return TypedResults.Ok(new TraceListView([.. page.Items.Select(TraceView.From)], page.Next?.Encode()));
    }

    private static async Task<IResult> GetTraceAsync(
        Guid projectId,
        string traceId,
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

        if (!TraceIds.TryParseTraceId(traceId, out var id))
        {
            return NotFound();
        }

        if (QueryInput.TraceDays(request.Query, time.GetUtcNow(), out var days) is { } invalid)
        {
            return invalid;
        }

        var trace = await traces.GetAsync(projectId, id, days, cancellationToken);
        return trace is null
            ? NotFound()
            : TypedResults.Ok(new TraceDetailView(
                TraceView.From(trace.Trace), trace.Metadata, [.. trace.Spans.Select(SpanView.From)], trace.Truncated));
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

    private static async Task<IResult?> DenyAsync(
        PulseDbContext db, ClaimsPrincipal principal, Guid projectId, CancellationToken cancellationToken) =>
        TenantAccess.Deny(await TenantAccess.ProjectRoleAsync(db, principal, projectId, cancellationToken), ownerOnly: false);

    private static IResult NotFound() => DashboardProblems.Result(DashboardProblems.NotFound());
}
