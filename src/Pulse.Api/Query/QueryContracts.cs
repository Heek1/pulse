using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Primitives;
using Pulse.Api.Auth;
using Pulse.Core.Budgets;
using Pulse.Core.Feedback;
using Pulse.Core.Ingest;
using Pulse.Core.Pricing;
using Pulse.Core.Query;
using Pulse.Core.Simulation;
using Pulse.Data.Evals;
using Pulse.Data.Query;

namespace Pulse.Api.Query;

/// <summary>What a person thought of a trace's answer (docs/decisions/0051).</summary>
internal sealed record FeedbackView(string Rating, string? Comment, DateTimeOffset RatedAt)
{
    public static FeedbackView? From(TraceRating? feedback) =>
        feedback is null ? null : new FeedbackView(FeedbackWireNames.Format(feedback.Rating), feedback.Comment, feedback.RatedAt);
}

/// <summary>A trace in a list or at the top of a trace view.</summary>
internal sealed record TraceView(
    string TraceId,
    string? Name,
    DateTimeOffset StartedAt,
    DateTimeOffset? EndedAt,
    double? DurationMs,
    string Status,
    string? UserRef,
    string? SessionRef,
    IReadOnlyList<string> Tags,
    int SpanCount,
    int ErrorCount,
    long InputTokens,
    long OutputTokens,
    decimal CostUsd,
    IReadOnlyList<string> Models,
    FeedbackView? Feedback)
{
    public static TraceView From(TraceSummary trace) => new(
        TraceIds.FormatTraceId(trace.TraceId),
        trace.Name,
        trace.StartedAt,
        trace.EndedAt,
        trace.EndedAt is { } ended ? (ended - trace.StartedAt).TotalMilliseconds : null,
        SpanWireNames.Format(trace.Status),
        trace.UserRef,
        trace.SessionRef,
        trace.Tags,
        trace.SpanCount,
        trace.ErrorCount,
        trace.InputTokens,
        trace.OutputTokens,
        trace.CostUsd,
        trace.Models,
        FeedbackView.From(trace.Feedback));
}

internal sealed record TraceListView(IReadOnlyList<TraceView> Items, string? NextCursor);

/// <summary>A session in a list or above its turns (docs/decisions/0049).</summary>
internal sealed record SessionView(
    string SessionRef,
    string? UserRef,
    DateTimeOffset StartedAt,
    DateTimeOffset EndedAt,
    double DurationMs,
    long Traces,
    long ErrorTraces,
    long InputTokens,
    long OutputTokens,
    decimal CostUsd,
    long RatedUp,
    long RatedDown)
{
    public static SessionView From(SessionSummary session) => new(
        session.SessionRef,
        session.UserRef,
        session.StartedAt,
        session.EndedAt,
        (session.EndedAt - session.StartedAt).TotalMilliseconds,
        session.Traces,
        session.ErrorTraces,
        session.InputTokens,
        session.OutputTokens,
        session.CostUsd,
        session.RatedUp,
        session.RatedDown);
}

internal sealed record SessionListView(IReadOnlyList<SessionView> Items, string? NextCursor);

/// <summary>Totals over the sessions a filter matches.</summary>
internal sealed record SessionTotalsView(
    DateTimeOffset From,
    DateTimeOffset To,
    long Sessions,
    long ErrorSessions,
    long Traces,
    long InputTokens,
    long OutputTokens,
    decimal CostUsd)
{
    public static SessionTotalsView Create(TimeWindow window, SessionTotals totals) => new(
        window.From,
        window.To,
        totals.Sessions,
        totals.ErrorSessions,
        totals.Traces,
        totals.InputTokens,
        totals.OutputTokens,
        totals.CostUsd);
}

/// <summary>A user in a list (docs/decisions/0052).</summary>
internal sealed record UserView(
    string UserRef,
    DateTimeOffset FirstSeenAt,
    DateTimeOffset LastSeenAt,
    long Sessions,
    long Traces,
    long ErrorTraces,
    long InputTokens,
    long OutputTokens,
    decimal CostUsd,
    long RatedUp,
    long RatedDown)
{
    public static UserView From(UserSummary user) => new(
        user.UserRef,
        user.FirstSeenAt,
        user.LastSeenAt,
        user.Sessions,
        user.Traces,
        user.ErrorTraces,
        user.InputTokens,
        user.OutputTokens,
        user.CostUsd,
        user.RatedUp,
        user.RatedDown);
}

internal sealed record UserListView(IReadOnlyList<UserView> Items, string? NextCursor);

/// <summary>Totals over the users a filter matches.</summary>
internal sealed record UserTotalsView(
    DateTimeOffset From,
    DateTimeOffset To,
    long Users,
    long ErrorUsers,
    long Traces,
    long InputTokens,
    long OutputTokens,
    decimal CostUsd,
    long TopUsers,
    decimal TopCostUsd,
    long UnnamedTraces)
{
    public static UserTotalsView Create(TimeWindow window, UserTotals totals) => new(
        window.From,
        window.To,
        totals.Users,
        totals.ErrorUsers,
        totals.Traces,
        totals.InputTokens,
        totals.OutputTokens,
        totals.CostUsd,
        totals.TopUsers,
        totals.TopCostUsd,
        totals.UnnamedTraces);
}

/// <summary>
/// One error: the failures that are the same (docs/decisions/0055). <c>isNew</c> says whether it was
/// first seen in the window, or is <c>null</c> when nothing older than the window is kept to tell.
/// </summary>
internal sealed record ErrorGroupView(
    string Id,
    string Kind,
    string Name,
    string? Message,
    long Errors,
    long Traces,
    long Users,
    DateTimeOffset FirstSeenAt,
    DateTimeOffset LastSeenAt,
    bool? IsNew,
    IReadOnlyList<string> Models,
    IReadOnlyList<int> Trend,
    ErrorLatestView Latest)
{
    public static ErrorGroupView From(ErrorGroup group, TimeWindow window, bool knowsNew) => new(
        group.Fingerprint.ToString("N"),
        SpanWireNames.Format(group.Kind),
        group.Name,
        group.Message,
        group.Errors,
        group.Traces,
        group.Users,
        group.FirstSeenAt,
        group.LastSeenAt,
        knowsNew ? group.FirstSeenAt >= window.From : null,
        group.Models,
        group.Trend,
        new ErrorLatestView(TraceIds.FormatTraceId(group.LatestTraceId), TraceIds.FormatSpanId(group.LatestSpanId), group.LastSeenAt));
}

/// <summary>The last time an error happened in the window.</summary>
internal sealed record ErrorLatestView(string TraceId, string SpanId, DateTimeOffset StartedAt);

internal sealed record ErrorTotalsView(long Errors, long Groups, long? NewGroups, long Traces, long Users);

internal sealed record ErrorPointView(DateTimeOffset At, long Errors);

internal sealed record ErrorListView(
    DateTimeOffset From,
    DateTimeOffset To,
    string Interval,
    ErrorTotalsView Totals,
    IReadOnlyList<ErrorPointView> Series,
    IReadOnlyList<ErrorGroupView> Items)
{
    public static ErrorListView Create(ErrorReport report, bool knowsNew) => new(
        report.Window.From,
        report.Window.To,
        report.Interval.Name,
        new ErrorTotalsView(report.Errors, report.Groups, knowsNew ? report.NewGroups : null, report.Traces, report.Users),
        [.. report.Series.Select(p => new ErrorPointView(p.At, p.Errors))],
        [.. report.Items.Select(g => ErrorGroupView.From(g, report.Window, knowsNew))]);
}

/// <summary>One time an error happened.</summary>
internal sealed record ErrorOccurrenceView(
    string TraceId, string SpanId, DateTimeOffset StartedAt, string? Message, string? Model, string? TraceName, string? UserRef)
{
    public static ErrorOccurrenceView From(ErrorOccurrence occurrence) => new(
        TraceIds.FormatTraceId(occurrence.TraceId),
        TraceIds.FormatSpanId(occurrence.SpanId),
        occurrence.StartedAt,
        occurrence.Message,
        occurrence.Model,
        occurrence.TraceName,
        occurrence.UserRef);
}

internal sealed record ErrorDetailView(
    DateTimeOffset From,
    DateTimeOffset To,
    string Interval,
    ErrorGroupView Error,
    IReadOnlyList<ErrorPointView> Series,
    IReadOnlyList<ErrorOccurrenceView> Occurrences)
{
    public static ErrorDetailView Create(ErrorReport report, IReadOnlyList<ErrorOccurrence> occurrences, bool knowsNew)
    {
        var list = ErrorListView.Create(report, knowsNew);
        return new ErrorDetailView(
            list.From, list.To, list.Interval, list.Items[0], list.Series, [.. occurrences.Select(ErrorOccurrenceView.From)]);
    }
}

/// <summary>One trace of a session, with what was asked and answered in it.</summary>
internal sealed record SessionTurnView(TraceView Trace, string? Asked, string? Answered);

internal sealed record SessionTurnsView(SessionView Session, IReadOnlyList<SessionTurnView> Turns, string? NextCursor)
{
    public static SessionTurnsView Create(SessionTurns session) => new(
        SessionView.From(session.Session),
        [.. session.Turns.Select(t => new SessionTurnView(TraceView.From(t.Trace), t.Asked, t.Answered))],
        session.Next?.Encode());
}

/// <summary>Totals over the traces a filter matches (docs/decisions/0023).</summary>
internal sealed record TraceTotalsView(
    DateTimeOffset From,
    DateTimeOffset To,
    long Traces,
    long ErrorTraces,
    long InputTokens,
    long OutputTokens,
    decimal CostUsd,
    double? P50Ms,
    double? P95Ms)
{
    public static TraceTotalsView Create(TimeWindow window, TraceTotals totals) => new(
        window.From,
        window.To,
        totals.Traces,
        totals.ErrorTraces,
        totals.InputTokens,
        totals.OutputTokens,
        totals.CostUsd,
        totals.P50Ms is { } p50 ? Math.Round(p50, 2) : null,
        totals.P95Ms is { } p95 ? Math.Round(p95, 2) : null);
}

/// <summary>A span in waterfall order, without its content.</summary>
internal sealed record SpanView(
    string SpanId,
    string? ParentSpanId,
    int Depth,
    string Kind,
    string Name,
    DateTimeOffset StartedAt,
    DateTimeOffset EndedAt,
    double DurationMs,
    string Status,
    string? ErrorMessage,
    string? Provider,
    string? Model,
    int? InputTokens,
    int? OutputTokens,
    decimal? CostUsd,
    int? CacheReadTokens,
    int? CacheWriteTokens,
    decimal? CacheSavedUsd,
    double? FirstTokenMs,
    SpanGuard? Guard,
    PromptView? Prompt,
    string? ErrorId)
{
    public static SpanView From(Placed<SpanSummary> placed)
    {
        var span = placed.Span;
        return new SpanView(
            TraceIds.FormatSpanId(span.SpanId),
            span.ParentSpanId is { } parent ? TraceIds.FormatSpanId(parent) : null,
            placed.Depth,
            SpanWireNames.Format(span.Kind),
            span.Name,
            span.StartedAt,
            span.EndedAt,
            span.DurationMs,
            SpanWireNames.Format(span.Status),
            span.ErrorMessage,
            span.Provider,
            span.Model,
            span.InputTokens,
            span.OutputTokens,
            span.CostUsd,
            span.CacheReadTokens,
            span.CacheWriteTokens,
            span.CacheSavedUsd,
            span.FirstTokenMs is { } firstToken ? Math.Round(firstToken, 2) : null,
            span.Guard,
            span.PromptName is { } prompt ? new PromptView(prompt, span.PromptVersion) : null,
            span.Error?.ToString("N"));
    }
}

/// <summary>The prompt a model call ran with (docs/decisions/0048); <c>version</c> is null when the app gave none.</summary>
internal sealed record PromptView(string Name, string? Version);

internal sealed record TraceDetailView(
    TraceView Trace, JsonElement? Metadata, IReadOnlyList<SpanView> Spans, bool Truncated, IReadOnlyList<SpanEvalView> Evals);

/// <summary>An evaluator's pass or fail on one span (docs/decisions/0044).</summary>
internal sealed record SpanEvalView(string SpanId, Guid EvaluatorId, string Name, bool Passed, string Reason, DateTimeOffset EvaluatedAt)
{
    public static SpanEvalView From(SpanEval result) =>
        new(TraceIds.FormatSpanId(result.SpanId), result.EvaluatorId, result.Name, result.Passed, result.Reason, result.EvaluatedAt);
}

internal sealed record SpanContentView(string SpanId, JsonElement? Input, JsonElement? Output, JsonElement? Attributes);

/// <summary>Model-call measures of a window or of one bucket.</summary>
internal sealed record StatsView(
    long Calls,
    long Errors,
    long InputTokens,
    long OutputTokens,
    decimal CostUsd,
    long CacheReadTokens,
    long CacheWriteTokens,
    decimal CacheSavedUsd,
    double? AvgMs,
    double? P50Ms,
    double? P95Ms,
    long StreamedCalls,
    double? FirstTokenP50Ms,
    double? FirstTokenP95Ms)
{
    public static StatsView From(CallStats stats) => new(
        stats.Calls,
        stats.Errors,
        stats.InputTokens,
        stats.OutputTokens,
        stats.CostUsd,
        stats.CacheReadTokens,
        stats.CacheWriteTokens,
        stats.CacheSavedUsd,
        Milliseconds(stats.AvgMs),
        Milliseconds(stats.P50Ms),
        Milliseconds(stats.P95Ms),
        stats.StreamedCalls,
        Milliseconds(stats.FirstTokenP50Ms),
        Milliseconds(stats.FirstTokenP95Ms));

    private static double? Milliseconds(double? value) => value is { } ms ? Math.Round(ms, 2) : null;
}

internal sealed record PointView(DateTimeOffset At, StatsView Stats);

internal sealed record ModelView(string Provider, string Model, StatsView Totals, IReadOnlyList<PointView> Series);

internal sealed record ModelMetricsView(
    DateTimeOffset From, DateTimeOffset To, string Interval, StatsView Totals, IReadOnlyList<PointView> Series, IReadOnlyList<ModelView> Models)
{
    public static ModelMetricsView Create(ModelMetricsReport report) => new(
        report.Window.From,
        report.Window.To,
        report.Interval.Name,
        StatsView.From(report.Totals),
        [.. report.Series.Select(Point)],
        [.. report.Models.Select(m => new ModelView(m.Provider, m.Model, StatsView.From(m.Totals), [.. m.Series.Select(Point)]))]);

    private static PointView Point(MetricsPoint point) => new(point.At, StatsView.From(point.Stats));
}

internal sealed record PrivacyKindView(string Kind, long Masked, long Spans);

internal sealed record PrivacyPointView(DateTimeOffset At, long Masked, IReadOnlyDictionary<string, long> Kinds);

internal sealed record PrivacySpanNameView(string Name, long Masked, IReadOnlyDictionary<string, long> Kinds);

/// <summary>What the SDK's Privacy Shield masked, by kind, over time and by span name: counts only (docs/decisions/0025).</summary>
internal sealed record PrivacyMetricsView(
    DateTimeOffset From,
    DateTimeOffset To,
    string Interval,
    long Masked,
    IReadOnlyList<PrivacyKindView> Kinds,
    IReadOnlyList<PrivacyPointView> Series,
    IReadOnlyList<PrivacySpanNameView> SpanNames)
{
    public static PrivacyMetricsView Create(PrivacyReport report) => new(
        report.Window.From,
        report.Window.To,
        report.Interval.Name,
        report.Masked,
        [.. report.Kinds.Select(k => new PrivacyKindView(k.Kind, k.Masked, k.Spans))],
        [.. report.Series.Select(p => new PrivacyPointView(p.At, p.Masked, p.Kinds))],
        [.. report.SpanNames.Select(n => new PrivacySpanNameView(n.Name, n.Masked, n.Kinds))]);
}

/// <summary>
/// Model calls made with one version of a prompt (docs/decisions/0048). <c>costPerCallUsd</c>
/// divides the cost by the priced calls only, so an unpriced model doesn't make a version look cheap.
/// </summary>
internal sealed record PromptVersionView(
    string? Version,
    long Calls,
    long PricedCalls,
    long Errors,
    long InputTokens,
    long OutputTokens,
    decimal CostUsd,
    decimal? CostPerCallUsd,
    double? AvgMs,
    double? P50Ms,
    double? P95Ms,
    IReadOnlyList<string> Models,
    DateTimeOffset FirstSeen,
    DateTimeOffset LastSeen)
{
    public static PromptVersionView From(PromptVersionStats stats) => new(
        stats.Version,
        stats.Calls,
        stats.PricedCalls,
        stats.Errors,
        stats.InputTokens,
        stats.OutputTokens,
        stats.CostUsd,
        PerCall(stats.CostUsd, stats.PricedCalls),
        Milliseconds(stats.AvgMs),
        Milliseconds(stats.P50Ms),
        Milliseconds(stats.P95Ms),
        stats.Models,
        stats.FirstSeen,
        stats.LastSeen);

    internal static decimal? PerCall(decimal cost, long pricedCalls) => pricedCalls > 0 ? Math.Round(cost / pricedCalls, 8) : null;

    internal static double? Milliseconds(double? value) => value is { } ms ? Math.Round(ms, 2) : null;
}

internal sealed record PromptSummaryView(string Name, long Calls, long Errors, decimal CostUsd, int VersionCount, IReadOnlyList<PromptVersionView> Versions)
{
    public static PromptSummaryView From(PromptSummary prompt) => new(
        prompt.Name, prompt.Calls, prompt.Errors, prompt.CostUsd, prompt.VersionCount, [.. prompt.Versions.Select(PromptVersionView.From)]);
}

/// <summary>The prompts used in a window, the most used first, each with its most recent versions.</summary>
internal sealed record PromptListView(DateTimeOffset From, DateTimeOffset To, IReadOnlyList<PromptSummaryView> Prompts)
{
    public static PromptListView Create(PromptList list) =>
        new(list.Window.From, list.Window.To, [.. list.Prompts.Select(PromptSummaryView.From)]);
}

/// <summary>One bucket of a version's series.</summary>
internal sealed record PromptPointView(
    DateTimeOffset At,
    long Calls,
    long Errors,
    long InputTokens,
    long OutputTokens,
    decimal CostUsd,
    decimal? CostPerCallUsd,
    double? AvgMs,
    double? P50Ms,
    double? P95Ms)
{
    public static PromptPointView From(PromptPoint point)
    {
        var stats = point.Stats;
        return new PromptPointView(
            point.At,
            stats.Calls,
            stats.Errors,
            stats.InputTokens,
            stats.OutputTokens,
            stats.CostUsd,
            PromptVersionView.PerCall(stats.CostUsd, stats.PricedCalls),
            PromptVersionView.Milliseconds(stats.AvgMs),
            PromptVersionView.Milliseconds(stats.P50Ms),
            PromptVersionView.Milliseconds(stats.P95Ms));
    }
}

internal sealed record PromptSeriesView(string? Version, IReadOnlyList<PromptPointView> Points);

internal sealed record PromptEvalVersionView(string? Version, long Passed, long Checked);

/// <summary>One evaluator's verdicts on the calls of each version it checked.</summary>
internal sealed record PromptEvalView(Guid EvaluatorId, string Name, string Kind, IReadOnlyList<PromptEvalVersionView> Versions);

/// <summary>How people rated the traces that used one version of a prompt (docs/decisions/0051).</summary>
internal sealed record PromptRatingsView(string? Version, long Up, long Down);

/// <summary>One prompt's versions side by side: totals, a series, each evaluator's verdicts and people's ratings per version.</summary>
internal sealed record PromptReportView(
    DateTimeOffset From,
    DateTimeOffset To,
    string Interval,
    PromptSummaryView Prompt,
    IReadOnlyList<PromptSeriesView> Series,
    IReadOnlyList<PromptEvalView> Evals,
    IReadOnlyList<PromptRatingsView> Ratings)
{
    public static PromptReportView Create(PromptReport report) => new(
        report.Window.From,
        report.Window.To,
        report.Interval.Name,
        PromptSummaryView.From(report.Prompt),
        [.. report.Series.Select(s => new PromptSeriesView(s.Version, [.. s.Points.Select(PromptPointView.From)]))],
        [.. report.Evals
            .GroupBy(e => (e.EvaluatorId, e.EvaluatorName, e.Kind))
            .Select(g => new PromptEvalView(
                g.Key.EvaluatorId,
                g.Key.EvaluatorName,
                g.Key.Kind,
                [.. g.Select(e => new PromptEvalVersionView(e.Version, e.Passed, e.Checked))]))],
        [.. report.Ratings.Select(r => new PromptRatingsView(r.Version, r.Up, r.Down))]);

    /// <summary>A prompt that made no calls in the window: nothing to compare.</summary>
    public static PromptReportView Empty(string name, TimeWindow window, MetricsInterval interval) =>
        new(window.From, window.To, interval.Name, new PromptSummaryView(name, 0, 0, 0m, 0, []), [], [], []);
}

internal sealed record FeedbackPointView(DateTimeOffset At, long Up, long Down);

/// <summary>Ratings over a window: totals and a series (docs/decisions/0051).</summary>
internal sealed record FeedbackMetricsView(
    DateTimeOffset From, DateTimeOffset To, string Interval, long Up, long Down, long Comments, IReadOnlyList<FeedbackPointView> Series)
{
    public static FeedbackMetricsView Create(FeedbackReport report) => new(
        report.Window.From,
        report.Window.To,
        report.Interval.Name,
        report.Up,
        report.Down,
        report.Comments,
        [.. report.Series.Select(p => new FeedbackPointView(p.At, p.Up, p.Down))]);
}

/// <summary>A model's list price now; a cache price is <c>null</c> when the input price applies (docs/decisions/0042).</summary>
internal sealed record PriceView(
    string Provider,
    string Model,
    decimal InputPerMTok,
    decimal OutputPerMTok,
    decimal? CacheReadPerMTok,
    decimal? CacheWritePerMTok,
    decimal? CacheWriteLongPerMTok)
{
    public static PriceView From(ModelPricePoint price) => new(
        price.Provider,
        price.Model,
        price.InputPerMTok,
        price.OutputPerMTok,
        price.CacheReadPerMTok,
        price.CacheWritePerMTok,
        price.CacheWriteLongPerMTok);
}

/// <summary>Every model Pulse can price, with its price at <see cref="At"/>.</summary>
internal sealed record PriceListView(DateTimeOffset At, IReadOnlyList<PriceView> Models);

internal sealed record ModelRefView(string Provider, string Model);

internal sealed record SwapTotalsView(
    long Calls,
    long InputTokens,
    long OutputTokens,
    long CacheReadTokens,
    long CacheWriteTokens,
    decimal RecordedCostUsd,
    decimal SimulatedCostUsd);

internal sealed record SwapDayView(string Day, long Calls, long InputTokens, long OutputTokens, decimal RecordedCostUsd, decimal SimulatedCostUsd);

internal sealed record SwapFeatureView(string? Name, long Calls, long InputTokens, long OutputTokens, decimal RecordedCostUsd, decimal SimulatedCostUsd);

internal sealed record SwapUserView(string UserRef, long Calls, long InputTokens, long OutputTokens, decimal RecordedCostUsd, decimal SimulatedCostUsd);

internal sealed record SwapModelView(
    string Provider,
    string Model,
    long Calls,
    long InputTokens,
    long OutputTokens,
    long CacheReadTokens,
    long CacheWriteTokens,
    decimal RecordedCostUsd,
    decimal SimulatedCostUsd,
    long UnpricedCalls);

internal sealed record LatencyView(long Calls, double? P50Ms, double? P95Ms)
{
    public static LatencyView From(LatencyEstimate estimate) => new(
        estimate.Calls,
        estimate.P50Ms is { } p50 ? Math.Round(p50, 2) : null,
        estimate.P95Ms is { } p95 ? Math.Round(p95, 2) : null);
}

internal sealed record SwapLatencyView(LatencyView Recorded, LatencyView Target);

/// <summary>The window's recorded model calls next to the same calls on the target model (docs/decisions/0022).</summary>
internal sealed record ModelSwapView(
    DateTimeOffset From,
    DateTimeOffset To,
    PriceView Target,
    ModelRefView? Source,
    SwapTotalsView Totals,
    long UnpricedCalls,
    SwapLatencyView Latency,
    IReadOnlyList<SwapDayView> Days,
    IReadOnlyList<SwapFeatureView> Features,
    IReadOnlyList<SwapUserView> Users,
    IReadOnlyList<SwapModelView> Models)
{
    public static ModelSwapView Create(TimeWindow window, (string Provider, string Model)? source, ModelSwapResult result) => new(
        window.From,
        window.To,
        PriceView.From(result.Target),
        source is { } s ? new ModelRefView(s.Provider, s.Model) : null,
        new SwapTotalsView(
            result.Totals.Calls,
            result.Totals.InputTokens,
            result.Totals.OutputTokens,
            result.Totals.CacheReadTokens,
            result.Totals.CacheWriteTokens,
            result.Totals.RecordedCostUsd,
            result.Totals.SimulatedCostUsd),
        result.UnpricedCalls,
        new SwapLatencyView(LatencyView.From(result.RecordedLatency), LatencyView.From(result.TargetLatency)),
        [.. result.Days.Select(l => new SwapDayView(l.Key!, l.Calls, l.InputTokens, l.OutputTokens, l.RecordedCostUsd, l.SimulatedCostUsd))],
        [.. result.Features.Select(l => new SwapFeatureView(l.Key, l.Calls, l.InputTokens, l.OutputTokens, l.RecordedCostUsd, l.SimulatedCostUsd))],
        [.. result.Users.Select(l => new SwapUserView(l.Key!, l.Calls, l.InputTokens, l.OutputTokens, l.RecordedCostUsd, l.SimulatedCostUsd))],
        [.. result.Models.Select(m => new SwapModelView(
            m.Provider,
            m.Model,
            m.Calls,
            m.InputTokens,
            m.OutputTokens,
            m.CacheReadTokens,
            m.CacheWriteTokens,
            m.RecordedCostUsd,
            m.SimulatedCostUsd,
            m.UnpricedCalls))]);
}

/// <summary>A parsed model swap request: the target is looked up in the price table afterwards.</summary>
internal sealed record ModelSwapRequest(TimeWindow Window, string TargetProvider, string TargetModel, (string Provider, string Model)? Source);

/// <summary>A parsed trace-list request.</summary>
internal sealed record TraceListRequest(TraceFilter Filter, TraceOrder Order, TraceCursor? After, int Limit);

/// <summary>A valid session list request.</summary>
internal sealed record SessionListRequest(SessionFilter Filter, SessionOrder Order, ActivityCursor? After, int Limit);

/// <summary>A valid user list request.</summary>
internal sealed record UserListRequest(UserFilter Filter, UserOrder Order, ActivityCursor? After, int Limit);

/// <summary>A valid error list request.</summary>
internal sealed record ErrorListRequest(ErrorFilter Filter, ErrorOrder Order, MetricsInterval Interval, int Limit);

/// <summary>A valid request for one session's turns.</summary>
internal sealed record SessionTurnsRequest(string SessionRef, TimeWindow Window, TraceCursor? After);

/// <summary>A parsed export request (decision 0031).</summary>
internal sealed record ExportRequest(TraceFilter Filter, TraceCursor? After, bool Content);

/// <summary>
/// Query-string parameters of the query API. Each parser returns <c>null</c> when
/// the input is valid, or the <c>400 validation_failed</c> response that names
/// the offending parameter. Empty values count as absent.
/// </summary>
internal static class QueryInput
{
    public const int DefaultPageSize = 50;
    public const int MaxTextLength = 256;
    public const int MaxProviderLength = 64;
    public const int MaxModelLength = 128;
    public const int MaxTagLength = 64;
    public const int MaxPromptNameLength = 128;
    public const int MaxPromptVersionLength = 64;

    /// <summary>The highest <c>minCostUsd</c>, far above any one trace.</summary>
    public const decimal MaxCostUsd = 1_000_000m;

    /// <summary>The highest <c>minDurationMs</c>: the longest window.</summary>
    public static readonly long MaxDurationMs = (long)TimeWindow.MaxLength.TotalMilliseconds;

    private static readonly DateTimeOffset Earliest = new(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Latest = new(9000, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public static IResult? TraceList(IQueryCollection query, DateTimeOffset now, out TraceListRequest request)
    {
        request = null!;
        if (Traces(query, now, out var filter) is { } filterError)
        {
            return filterError;
        }

        if (Order(query, out var order) is { } orderError)
        {
            return orderError;
        }

        if (Limit(query, out var limit) is { } limitError)
        {
            return limitError;
        }

        if (Cursor(query, out var after) is { } cursorError)
        {
            return cursorError;
        }

        if (after is not null && order != TraceOrder.Newest)
        {
            return Invalid("cursor", "Only the newest-first order has further pages; a sorted list is the top of its window.");
        }

        request = new TraceListRequest(filter, order, after, limit);
        return null;
    }

    /// <summary>The filter parameters that the trace list and the trace totals share.</summary>
    public static IResult? Traces(IQueryCollection query, DateTimeOffset now, out TraceFilter filter)
    {
        filter = null!;
        if (Window(query, now, out var window) is { } windowError)
        {
            return windowError;
        }

        if (Status(query, out var status) is { } statusError)
        {
            return statusError;
        }

        if (Text(query, "provider", MaxProviderLength, out var provider) is { } providerError)
        {
            return providerError;
        }

        if (Text(query, "model", MaxModelLength, out var model) is { } modelError)
        {
            return modelError;
        }

        if (Text(query, "prompt", MaxPromptNameLength, out var prompt) is { } promptError)
        {
            return promptError;
        }

        if (Text(query, "promptVersion", MaxPromptVersionLength, out var promptVersion) is { } versionError)
        {
            return versionError;
        }

        if (promptVersion is not null && prompt is null)
        {
            return Invalid("promptVersion", "A version belongs to a prompt; give prompt too.");
        }

        if (Text(query, "user", MaxTextLength, out var userRef) is { } userError)
        {
            return userError;
        }

        if (Text(query, "session", MaxTextLength, out var sessionRef) is { } sessionError)
        {
            return sessionError;
        }

        if (Text(query, "name", MaxTextLength, out var name) is { } nameError)
        {
            return nameError;
        }

        if (Tags(query, out var tags) is { } tagError)
        {
            return tagError;
        }

        if (MinDuration(query, out var minDuration) is { } durationError)
        {
            return durationError;
        }

        if (MinCost(query, out var minCost) is { } costError)
        {
            return costError;
        }

        if (Feedback(query, out var feedback) is { } feedbackError)
        {
            return feedbackError;
        }

        filter = new TraceFilter
        {
            Window = window,
            Status = status,
            Provider = provider?.ToLowerInvariant(),
            Model = model,
            PromptName = prompt,
            PromptVersion = promptVersion,
            Tags = tags,
            UserRef = userRef,
            SessionRef = sessionRef,
            NameContains = name,
            MinDuration = minDuration,
            MinCostUsd = minCost,
            Feedback = feedback,
        };
        return null;
    }

    public static IResult? SessionList(IQueryCollection query, DateTimeOffset now, out SessionListRequest request)
    {
        request = null!;
        if (Sessions(query, now, out var filter) is { } filterError)
        {
            return filterError;
        }

        if (SessionSort(query, out var order) is { } orderError)
        {
            return orderError;
        }

        if (Limit(query, out var limit) is { } limitError)
        {
            return limitError;
        }

        if (ActivityCursorOf(query, order == SessionOrder.Recent, out var after) is { } cursorError)
        {
            return cursorError;
        }

        request = new SessionListRequest(filter, order, after, limit);
        return null;
    }

    /// <summary>The filter parameters that the session list and the session totals share.</summary>
    public static IResult? Sessions(IQueryCollection query, DateTimeOffset now, out SessionFilter filter)
    {
        filter = null!;
        if (Window(query, now, out var window) is { } windowError)
        {
            return windowError;
        }

        if (Status(query, out var status) is { } statusError)
        {
            return statusError;
        }

        if (Text(query, "user", MaxTextLength, out var userRef) is { } userError)
        {
            return userError;
        }

        filter = new SessionFilter { Window = window, Status = status, UserRef = userRef };
        return null;
    }

    public static IResult? UserList(IQueryCollection query, DateTimeOffset now, out UserListRequest request)
    {
        request = null!;
        if (Users(query, now, out var filter) is { } filterError)
        {
            return filterError;
        }

        if (UserSort(query, out var order) is { } orderError)
        {
            return orderError;
        }

        if (Limit(query, out var limit) is { } limitError)
        {
            return limitError;
        }

        if (ActivityCursorOf(query, order == UserOrder.Recent, out var after) is { } cursorError)
        {
            return cursorError;
        }

        request = new UserListRequest(filter, order, after, limit);
        return null;
    }

    /// <summary>The filter parameters that the user list and the user totals share, which are those of sessions.</summary>
    public static IResult? Users(IQueryCollection query, DateTimeOffset now, out UserFilter filter)
    {
        filter = null!;
        if (Sessions(query, now, out var shared) is { } error)
        {
            return error;
        }

        filter = new UserFilter { Window = shared.Window, Status = shared.Status, UserRef = shared.UserRef };
        return null;
    }

    /// <summary>The window, step, filters, order and length of the error list.</summary>
    public static IResult? ErrorList(IQueryCollection query, DateTimeOffset now, out ErrorListRequest request)
    {
        request = null!;
        if (Metrics(query, now, out var window, out var interval) is { } windowError)
        {
            return windowError;
        }

        if (Kind(query, out var kind) is { } kindError)
        {
            return kindError;
        }

        if (Text(query, "model", MaxModelLength, out var model) is { } modelError)
        {
            return modelError;
        }

        if (ErrorSort(query, out var order) is { } orderError)
        {
            return orderError;
        }

        if (Limit(query, out var limit) is { } limitError)
        {
            return limitError;
        }

        request = new ErrorListRequest(new ErrorFilter { Window = window, Kind = kind, Model = model }, order, interval, limit);
        return null;
    }

    /// <summary>
    /// The session, window and page of one session's turns. Without a window it is
    /// the longest one, so the whole conversation is there.
    /// </summary>
    public static IResult? SessionTurns(IQueryCollection query, DateTimeOffset now, out SessionTurnsRequest request)
    {
        request = null!;
        if (Text(query, "session", MaxTextLength, out var sessionRef) is { } sessionError)
        {
            return sessionError;
        }

        if (sessionRef is null)
        {
            return Invalid("session", "Name the session, as the session list returns it.");
        }

        if (Window(query, now, out var window, TimeWindow.MaxLength) is { } windowError)
        {
            return windowError;
        }

        if (Cursor(query, out var after) is { } cursorError)
        {
            return cursorError;
        }

        request = new SessionTurnsRequest(sessionRef, window, after);
        return null;
    }

    /// <summary>
    /// Storage days to look for one trace in: around <c>at</c> (the trace's start,
    /// as lists return it) when given, otherwise the longest retention.
    /// </summary>
    public static IResult? TraceDays(IQueryCollection query, DateTimeOffset now, out StorageDays days)
    {
        days = default;
        if (Time(query, "at", out var at) is { } error)
        {
            return error;
        }

        days = at is { } start ? StorageDays.Around(start, start) : StorageDays.Around(now - TimeWindow.MaxLength, now);
        return null;
    }

    public static IResult? Metrics(IQueryCollection query, DateTimeOffset now, out TimeWindow window, out MetricsInterval interval)
    {
        interval = null!;
        if (Window(query, now, out window) is { } windowError)
        {
            return windowError;
        }

        if (Single(query, "interval", out var name) is { } intervalError)
        {
            return intervalError;
        }

        if (name is null)
        {
            interval = MetricsInterval.For(window);
            return null;
        }

        if (!MetricsInterval.TryParse(name, out interval))
        {
            return Invalid("interval", "Use " + string.Join(", ", MetricsInterval.All.Select(i => i.Name)) + ".");
        }

        return interval.Points(window) > MetricsInterval.MaxPoints
            ? Invalid("interval", $"At most {MetricsInterval.MaxPoints} points per series; choose a longer interval.")
            : null;
    }

    /// <summary>The window Privacy Shield metrics cover when none is given.</summary>
    public static readonly TimeSpan PrivacyLength = TimeSpan.FromDays(7);

    /// <summary>
    /// The window and step of Privacy Shield metrics. Counts are kept per hour, so the
    /// step is one hour or longer; without one, the finest that keeps the series short.
    /// </summary>
    public static IResult? Privacy(IQueryCollection query, DateTimeOffset now, out TimeWindow window, out MetricsInterval interval) =>
        Hourly(query, now, PrivacyLength, "Privacy counts", out window, out interval);

    /// <summary>The window prompt metrics cover when none is given: long enough to see a rollout.</summary>
    public static readonly TimeSpan PromptLength = TimeSpan.FromDays(7);

    /// <summary>The window of the prompt list.</summary>
    public static IResult? Prompts(IQueryCollection query, DateTimeOffset now, out TimeWindow window) =>
        Window(query, now, out window, PromptLength);

    /// <summary>
    /// The prompt, window and step of one prompt's versions. Prompt counts are kept per hour,
    /// so the step is one hour or longer, as for Privacy Shield metrics.
    /// </summary>
    public static IResult? PromptVersions(
        IQueryCollection query, DateTimeOffset now, out string name, out TimeWindow window, out MetricsInterval interval)
    {
        name = null!;
        interval = null!;
        window = default;
        if (Text(query, "name", MaxPromptNameLength, out var given) is { } nameError)
        {
            return nameError;
        }

        if (given is null)
        {
            return Invalid("name", "Give the prompt's name.");
        }

        name = given;
        return Hourly(query, now, PromptLength, "Prompt counts", out window, out interval);
    }

    /// <summary>The window ratings cover when none is given.</summary>
    public static readonly TimeSpan FeedbackLength = TimeSpan.FromDays(7);

    /// <summary>The window and step of ratings. People click far too rarely for a step under an hour.</summary>
    public static IResult? FeedbackMetrics(IQueryCollection query, DateTimeOffset now, out TimeWindow window, out MetricsInterval interval) =>
        Hourly(query, now, FeedbackLength, "Ratings", out window, out interval);

    /// <summary>A window and a step of one hour or longer, for counts by the hour.</summary>
    private static IResult? Hourly(
        IQueryCollection query, DateTimeOffset now, TimeSpan defaultLength, string counts, out TimeWindow window, out MetricsInterval interval)
    {
        interval = null!;
        if (Window(query, now, out window, defaultLength) is { } windowError)
        {
            return windowError;
        }

        if (Single(query, "interval", out var name) is { } intervalError)
        {
            return intervalError;
        }

        var hourly = MetricsInterval.All.Where(i => i.Step >= PrivacyMetricsReader.Resolution).ToList();
        if (name is null)
        {
            var length = window;
            interval = hourly.FirstOrDefault(i => i.Points(length) <= MetricsInterval.TargetPoints) ?? hourly[^1];
            return null;
        }

        interval = hourly.FirstOrDefault(i => i.Name == name)!;
        if (interval is null)
        {
            return Invalid("interval", $"{counts} are counted per hour; use " + string.Join(", ", hourly.Select(i => i.Name)) + ".");
        }

        return interval.Points(window) > MetricsInterval.MaxPoints
            ? Invalid("interval", $"At most {MetricsInterval.MaxPoints} points per series; choose a longer interval.")
            : null;
    }

    /// <summary>The longest window a model swap simulation covers, and its default.</summary>
    public static readonly TimeSpan SimulationLength = TimeSpan.FromDays(30);

    public static IResult? ModelSwap(IQueryCollection query, DateTimeOffset now, out ModelSwapRequest request)
    {
        request = null!;
        if (Window(query, now, out var window, SimulationLength) is { } windowError)
        {
            return windowError;
        }

        if (window.Length > ModelSwapReader.MaxWindow)
        {
            return Invalid("from", $"A simulation covers at most {ModelSwapReader.MaxWindow.TotalDays:0} days.");
        }

        if (Text(query, "targetProvider", MaxProviderLength, out var targetProvider) is { } targetProviderError)
        {
            return targetProviderError;
        }

        if (Text(query, "targetModel", MaxModelLength, out var targetModel) is { } targetModelError)
        {
            return targetModelError;
        }

        if (targetProvider is null || targetModel is null)
        {
            return Invalid(targetProvider is null ? "targetProvider" : "targetModel", "Name the model to simulate: targetProvider and targetModel.");
        }

        if (Text(query, "sourceProvider", MaxProviderLength, out var sourceProvider) is { } sourceProviderError)
        {
            return sourceProviderError;
        }

        if (Text(query, "sourceModel", MaxModelLength, out var sourceModel) is { } sourceModelError)
        {
            return sourceModelError;
        }

        if ((sourceProvider is null) != (sourceModel is null))
        {
            return Invalid(sourceProvider is null ? "sourceProvider" : "sourceModel", "Give sourceProvider and sourceModel together, or neither for every model call.");
        }

        request = new ModelSwapRequest(
            window,
            targetProvider,
            targetModel,
            sourceProvider is null ? null : (sourceProvider.ToLowerInvariant(), sourceModel!));
        return null;
    }

    /// <summary>The target model has no price, so the simulation cannot run.</summary>
    public static IResult UnknownModel() =>
        Invalid("targetModel", "Pulse has no price for this model; GET /v1/prices lists the models it can price.");

    private static IResult? Window(IQueryCollection query, DateTimeOffset now, out TimeWindow window, TimeSpan? defaultLength = null)
    {
        window = default;
        if (Time(query, "from", out var from) is { } fromError)
        {
            return fromError;
        }

        if (Time(query, "to", out var to) is { } toError)
        {
            return toError;
        }

        var end = to ?? now;
        var start = from ?? end - (defaultLength ?? TimeWindow.DefaultLength);
        if (end <= start)
        {
            return Invalid("to", "Must be later than from (which defaults to 24 hours before to).");
        }

        if (end - start > TimeWindow.MaxLength)
        {
            return Invalid("from", $"The window may be at most {TimeWindow.MaxLength.TotalDays:0} days long.");
        }

        window = new TimeWindow(start, end);
        return null;
    }

    private static IResult? Status(IQueryCollection query, out SpanStatus? status)
    {
        status = null;
        if (Single(query, "status", out var text) is { } error)
        {
            return error;
        }

        if (text is null)
        {
            return null;
        }

        if (!SpanWireNames.TryParseStatus(text, out var parsed))
        {
            return Invalid("status", "Use ok or error.");
        }

        status = parsed;
        return null;
    }

    private static IResult? Feedback(IQueryCollection query, out FeedbackFilter? feedback)
    {
        feedback = null;
        if (Single(query, "feedback", out var text) is { } error)
        {
            return error;
        }

        if (text is null)
        {
            return null;
        }

        if (!FeedbackWireNames.TryParseFilter(text, out var parsed))
        {
            return Invalid("feedback", "Use up, down, any or comment.");
        }

        feedback = parsed;
        return null;
    }

    private static IResult? Order(IQueryCollection query, out TraceOrder order)
    {
        order = TraceOrder.Newest;
        if (Single(query, "sort", out var text) is { } error)
        {
            return error;
        }

        switch (text)
        {
            case null or "newest":
                return null;
            case "slowest":
                order = TraceOrder.Slowest;
                return null;
            case "costliest":
                order = TraceOrder.Costliest;
                return null;
            default:
                return Invalid("sort", "Use newest, slowest or costliest.");
        }
    }

    private static IResult? SessionSort(IQueryCollection query, out SessionOrder order)
    {
        order = SessionOrder.Recent;
        if (Single(query, "sort", out var text) is { } error)
        {
            return error;
        }

        switch (text)
        {
            case null or "recent":
                return null;
            case "busiest":
                order = SessionOrder.Busiest;
                return null;
            case "costliest":
                order = SessionOrder.Costliest;
                return null;
            default:
                return Invalid("sort", "Use recent, busiest or costliest.");
        }
    }

    private static IResult? UserSort(IQueryCollection query, out UserOrder order)
    {
        order = UserOrder.Costliest;
        if (Single(query, "sort", out var text) is { } error)
        {
            return error;
        }

        switch (text)
        {
            case null or "costliest":
                return null;
            case "busiest":
                order = UserOrder.Busiest;
                return null;
            case "failing":
                order = UserOrder.Failing;
                return null;
            case "recent":
                order = UserOrder.Recent;
                return null;
            default:
                return Invalid("sort", "Use costliest, busiest, failing or recent.");
        }
    }

    private static IResult? ErrorSort(IQueryCollection query, out ErrorOrder order)
    {
        order = ErrorOrder.Frequent;
        if (Single(query, "sort", out var text) is { } error)
        {
            return error;
        }

        switch (text)
        {
            case null or "frequent":
                return null;
            case "newest":
                order = ErrorOrder.Newest;
                return null;
            case "recent":
                order = ErrorOrder.Recent;
                return null;
            default:
                return Invalid("sort", "Use frequent, newest or recent.");
        }
    }

    private static IResult? Kind(IQueryCollection query, out SpanKind? kind)
    {
        kind = null;
        if (Single(query, "kind", out var text) is { } error)
        {
            return error;
        }

        if (text is null)
        {
            return null;
        }

        if (!SpanWireNames.TryParseKind(text, out var parsed))
        {
            return Invalid("kind", "Use llm, tool, retrieval, chain or agent.");
        }

        kind = parsed;
        return null;
    }

    /// <summary>Where a list of sessions or users goes on, when it is ordered by latest activity.</summary>
    private static IResult? ActivityCursorOf(IQueryCollection query, bool paged, out ActivityCursor? after)
    {
        after = null;
        if (Single(query, "cursor", out var text) is { } error)
        {
            return error;
        }

        if (text is null)
        {
            return null;
        }

        if (!ActivityCursor.TryDecode(text, out var cursor))
        {
            return Invalid("cursor", "Use the nextCursor of a previous page.");
        }

        if (!paged)
        {
            return Invalid("cursor", "Only the most recent first order has further pages; a sorted list is the top of its window.");
        }

        after = cursor;
        return null;
    }

    private static IResult? MinDuration(IQueryCollection query, out TimeSpan? minDuration)
    {
        minDuration = null;
        if (Single(query, "minDurationMs", out var text) is { } error)
        {
            return error;
        }

        if (text is null)
        {
            return null;
        }

        if (!long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var milliseconds) || milliseconds > MaxDurationMs)
        {
            return Invalid("minDurationMs", $"A whole number of milliseconds from 0 to {MaxDurationMs}.");
        }

        minDuration = TimeSpan.FromMilliseconds(milliseconds);
        return null;
    }

    private static IResult? MinCost(IQueryCollection query, out decimal? minCost)
    {
        minCost = null;
        if (Single(query, "minCostUsd", out var text) is { } error)
        {
            return error;
        }

        if (text is null)
        {
            return null;
        }

        if (!decimal.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var usd) || usd > MaxCostUsd)
        {
            return Invalid("minCostUsd", "US dollars from 0 to 1000000, such as 0.05.");
        }

        minCost = usd;
        return null;
    }

    private static IResult? Limit(IQueryCollection query, out int limit)
    {
        limit = DefaultPageSize;
        if (Single(query, "limit", out var text) is { } error)
        {
            return error;
        }

        if (text is not null
            && (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out limit)
                || limit is < 1 or > TraceReader.MaxPageSize))
        {
            return Invalid("limit", $"A whole number from 1 to {TraceReader.MaxPageSize}.");
        }

        return null;
    }

    /// <summary>The traces filters, a <c>cursor</c> from an earlier export, and <c>content</c> (default true).</summary>
    public static IResult? Export(IQueryCollection query, DateTimeOffset now, out ExportRequest request)
    {
        request = null!;
        if (Traces(query, now, out var filter) is { } filterError)
        {
            return filterError;
        }

        if (Cursor(query, out var after) is { } cursorError)
        {
            return cursorError;
        }

        if (Single(query, "content", out var text) is { } contentError)
        {
            return contentError;
        }

        if (text is not (null or "true" or "false"))
        {
            return Invalid("content", "Use true or false.");
        }

        request = new ExportRequest(filter, after, text != "false");
        return null;
    }

    private static IResult? Cursor(IQueryCollection query, out TraceCursor? after)
    {
        after = null;
        if (Single(query, "cursor", out var text) is { } error)
        {
            return error;
        }

        if (text is null)
        {
            return null;
        }

        if (!TraceCursor.TryDecode(text, out var cursor))
        {
            return Invalid("cursor", "Use the nextCursor of a previous page.");
        }

        after = cursor;
        return null;
    }

    private static IResult? Time(IQueryCollection query, string name, out DateTimeOffset? value)
    {
        value = null;
        if (Single(query, name, out var text) is { } error)
        {
            return error;
        }

        if (text is null)
        {
            return null;
        }

        if (!DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
            || parsed < Earliest
            || parsed > Latest)
        {
            return Invalid(name, "An RFC 3339 timestamp such as 2026-12-02T12:00:00Z.");
        }

        value = parsed.ToUniversalTime();
        return null;
    }

    private static IResult? Text(IQueryCollection query, string name, int maxLength, out string? value)
    {
        if (Single(query, name, out value) is { } error)
        {
            return error;
        }

        if (value is not null && (value.Length > maxLength || value.Any(char.IsControl)))
        {
            value = null;
            return Invalid(name, $"At most {maxLength} characters, without control characters.");
        }

        return null;
    }

    private static IResult? Tags(IQueryCollection query, out IReadOnlyList<string> tags)
    {
        tags = [];
        var values = query["tag"].Where(v => !string.IsNullOrEmpty(v)).Select(v => v!).Distinct(StringComparer.Ordinal).ToList();
        if (values.Count > TraceFilter.MaxTags)
        {
            return Invalid("tag", $"At most {TraceFilter.MaxTags} tags.");
        }

        if (values.Any(t => t.Length > MaxTagLength || t.Any(char.IsControl)))
        {
            return Invalid("tag", $"Tags have at most {MaxTagLength} characters, without control characters.");
        }

        tags = values;
        return null;
    }

    private static IResult? Single(IQueryCollection query, string name, out string? value)
    {
        value = null;
        if (!query.TryGetValue(name, out StringValues values))
        {
            return null;
        }

        if (values.Count > 1)
        {
            return Invalid(name, "Give at most one value.");
        }

        value = string.IsNullOrEmpty(values[0]) ? null : values[0];
        return null;
    }

    private static IResult Invalid(string field, string message) =>
        DashboardProblems.Result(DashboardProblems.ValidationFailed(field, message));
}
