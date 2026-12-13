using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Pulse.Api.Auth;
using Pulse.Core.Evals;
using Pulse.Core.Ingest;
using Pulse.Core.Replay;
using Pulse.Data;
using Pulse.Data.Audit;
using Pulse.Data.Entities;
using Pulse.Data.Evals;

namespace Pulse.Api.Management;

/// <summary>
/// A project's evaluators and their results (docs/decisions/0044). Members read
/// them and preview a rule on recent calls; owners add, change and remove them and
/// check recent calls with a rule. The workers check new calls as they store them,
/// and grade a sample of them with judges.
/// </summary>
internal static class EvaluatorEndpoints
{
    public const string RuleKind = "rule";

    /// <summary>Days a list or a tally may look back.</summary>
    public const int MaxDays = 30;

    public const int DefaultDays = 7;

    /// <summary>Results one list returns.</summary>
    public const int MaxResults = 100;

    public static void Map(RouteGroupBuilder v1)
    {
        v1.MapGet("/projects/{projectId:guid}/evaluators", ListAsync);
        v1.MapPost("/projects/{projectId:guid}/evaluators", CreateAsync);
        v1.MapPost("/projects/{projectId:guid}/evaluators/preview", PreviewAsync);
        v1.MapPut("/projects/{projectId:guid}/evaluators/{evaluatorId:guid}", UpdateAsync);
        v1.MapDelete("/projects/{projectId:guid}/evaluators/{evaluatorId:guid}", RemoveAsync);
        v1.MapPost("/projects/{projectId:guid}/evaluators/{evaluatorId:guid}/check-recent", CheckRecentAsync);
        v1.MapGet("/projects/{projectId:guid}/evaluators/{evaluatorId:guid}/results", ResultsAsync);
    }

    /// <summary>The evaluators, and their passes and checks per day and model over the last <c>days</c>.</summary>
    private static async Task<IResult> ListAsync(
        Guid projectId,
        int? days,
        ClaimsPrincipal principal,
        PulseDbContext db,
        EvalStore store,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (TenantAccess.Deny(await TenantAccess.ProjectRoleAsync(db, principal, projectId, cancellationToken), ownerOnly: false) is { } denied)
        {
            return denied;
        }

        if (days is { } asked && asked is < 1 or > MaxDays)
        {
            return Invalid("days", $"From 1 to {MaxDays}.");
        }

        var window = days ?? DefaultDays;
        var evaluators = await db.Evaluators.AsNoTracking()
            .Where(e => e.ProjectId == projectId)
            .OrderBy(e => e.CreatedAt)
            .ThenBy(e => e.Id)
            .ToListAsync(cancellationToken);
        var now = time.GetUtcNow();
        var known = evaluators.Select(e => e.Id).ToHashSet();
        var from = StartOfDays(now, window);
        var tallies = (await store.TallyAsync(projectId, from, now, cancellationToken))
            .Where(t => known.Contains(t.EvaluatorId)) // a result written just as its evaluator was removed
            .Select(t => new EvalTallyView(t.EvaluatorId, t.Day, t.Model, t.Passed, t.Checked))
            .ToList();
        var firstDay = DateOnly.FromDateTime(from.UtcDateTime);
        var usage = await db.EvaluatorUsage.AsNoTracking()
            .Where(u => u.Day >= firstDay && db.Evaluators.Any(e => e.Id == u.EvaluatorId && e.ProjectId == projectId))
            .OrderBy(u => u.Day)
            .ThenBy(u => u.EvaluatorId)
            .Select(u => new JudgeUsageView(u.EvaluatorId, u.Day, u.Calls, u.InputTokens, u.OutputTokens, u.CostUsd, u.Unpriced))
            .ToListAsync(cancellationToken);
        return TypedResults.Ok(new EvaluatorsResponse([.. evaluators.Select(ToView)], tallies, usage, window, EvalRules.MaxEvaluatorsPerProject));
    }

    private static async Task<IResult> CreateAsync(
        Guid projectId,
        EvaluatorRequest? body,
        ClaimsPrincipal principal,
        PulseDbContext db,
        AuditLog audit,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (TenantAccess.Deny(await TenantAccess.ProjectRoleAsync(db, principal, projectId, cancellationToken), ownerOnly: true) is { } denied)
        {
            return denied;
        }

        if (Validate(body, requireName: true, RuleKind, out var settings) is { } invalid)
        {
            return invalid;
        }

        var enabled = body!.Enabled ?? true;
        if (await KeyProblemAsync(db, projectId, settings, enabled, cancellationToken) is { } keyMissing)
        {
            return keyMissing;
        }

        var now = time.GetUtcNow();
        var evaluator = new Evaluator
        {
            Id = Guid.CreateVersion7(now),
            ProjectId = projectId,
            Name = body.Name!.Trim(),
            Kind = settings.Kind,
            CreatedAt = now,
            UpdatedAt = now,
        };
        Apply(evaluator, body, settings, enabled);

        var actor = AuditActor.User(DashboardClaims.SignedInUserId(principal));
        var created = await audit.InTransactionAsync(async () =>
        {
            // The project row is the lock that keeps two requests from both adding the last evaluator.
            await db.Database.ExecuteSqlAsync($"SELECT 1 FROM projects WHERE id = {projectId} FOR UPDATE", cancellationToken);
            if (await db.Evaluators.CountAsync(e => e.ProjectId == projectId, cancellationToken) >= EvalRules.MaxEvaluatorsPerProject)
            {
                return false;
            }

            db.Evaluators.Add(evaluator);
            await db.SaveChangesAsync(cancellationToken);
            await audit.AppendForProjectAsync(projectId, actor, AuditEvents.EvaluatorCreated(evaluator), cancellationToken);
            return true;
        }, cancellationToken);

        return created
            ? TypedResults.Created($"/v1/projects/{projectId}/evaluators/{evaluator.Id}", ToView(evaluator))
            : DashboardProblems.Result(DashboardProblems.LimitReached("evaluators per project", EvalRules.MaxEvaluatorsPerProject));
    }

    /// <summary>
    /// Replaces an evaluator's settings. Results it wrote before stay: each says what
    /// the call was checked for at the time, and they expire with their calls.
    /// </summary>
    private static async Task<IResult> UpdateAsync(
        Guid projectId,
        Guid evaluatorId,
        EvaluatorRequest? body,
        ClaimsPrincipal principal,
        PulseDbContext db,
        AuditLog audit,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (TenantAccess.Deny(await TenantAccess.ProjectRoleAsync(db, principal, projectId, cancellationToken), ownerOnly: true) is { } denied)
        {
            return denied;
        }

        // An evaluator keeps its kind, so the request is read as one of that kind.
        var stored = await db.Evaluators.AsNoTracking()
            .Where(e => e.Id == evaluatorId && e.ProjectId == projectId)
            .Select(e => new { e.Kind, e.Enabled })
            .SingleOrDefaultAsync(cancellationToken);
        if (stored is null)
        {
            return DashboardProblems.Result(DashboardProblems.NotFound());
        }

        if (Validate(body, requireName: true, stored.Kind, out var settings) is { } invalid)
        {
            return invalid;
        }

        if (settings.Kind != stored.Kind)
        {
            return Invalid("kind", "An evaluator keeps its kind. Add a new one instead.");
        }

        if (await KeyProblemAsync(db, projectId, settings, body!.Enabled ?? stored.Enabled, cancellationToken) is { } keyMissing)
        {
            return keyMissing;
        }

        var actor = AuditActor.User(DashboardClaims.SignedInUserId(principal));
        var saved = await audit.InTransactionAsync(async () =>
        {
            var evaluator = await db.Evaluators.SingleOrDefaultAsync(e => e.Id == evaluatorId && e.ProjectId == projectId, cancellationToken);
            if (evaluator is null)
            {
                return null;
            }

            var before = Copy(evaluator);
            evaluator.Name = body.Name!.Trim();
            Apply(evaluator, body, settings, body.Enabled ?? evaluator.Enabled);
            if (SameSettings(before, evaluator))
            {
                return before; // nothing to save or record
            }

            evaluator.UpdatedAt = time.GetUtcNow();
            await db.SaveChangesAsync(cancellationToken);
            await audit.AppendForProjectAsync(projectId, actor, AuditEvents.EvaluatorUpdated(before, evaluator), cancellationToken);
            return evaluator;
        }, cancellationToken);

        return saved is null ? DashboardProblems.Result(DashboardProblems.NotFound()) : TypedResults.Ok(ToView(saved));
    }

    /// <summary>Removes an evaluator and every result it wrote.</summary>
    private static async Task<IResult> RemoveAsync(
        Guid projectId,
        Guid evaluatorId,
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
            var evaluator = await db.Evaluators.SingleOrDefaultAsync(e => e.Id == evaluatorId && e.ProjectId == projectId, cancellationToken);
            if (evaluator is null)
            {
                return false;
            }

            db.Evaluators.Remove(evaluator);
            await db.SaveChangesAsync(cancellationToken);
            await db.Database.ExecuteSqlAsync(
                $"DELETE FROM eval_results WHERE project_id = {projectId} AND evaluator_id = {evaluatorId}", cancellationToken);
            await audit.AppendForProjectAsync(projectId, actor, AuditEvents.EvaluatorRemoved(evaluator), cancellationToken);
            return true;
        }, cancellationToken);

        return TypedResults.NoContent();
    }

    /// <summary>
    /// Checks a rule, saved or not, on the most recent matching calls of the last
    /// week, and stores nothing. Members may preview: they can read those calls.
    /// </summary>
    private static async Task<IResult> PreviewAsync(
        Guid projectId,
        EvaluatorRequest? body,
        ClaimsPrincipal principal,
        PulseDbContext db,
        EvalStore store,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (TenantAccess.Deny(await TenantAccess.ProjectRoleAsync(db, principal, projectId, cancellationToken), ownerOnly: false) is { } denied)
        {
            return denied;
        }

        if (Validate(body, requireName: false, RuleKind, out var settings) is { } invalid)
        {
            return invalid;
        }

        if (settings.IsJudge)
        {
            return Invalid("kind", "Only a rule can be previewed: a judge would spend the project's credits on every call it grades.");
        }

        var evaluator = new RuleEvaluator(Guid.Empty, body!.SpanName, body.Model, EvalCheck.Create(settings.ParsedRule, body.Value));
        var now = time.GetUtcNow();
        var calls = await store.RecentCallsAsync(projectId, body.SpanName, body.Model, now - EvalRules.RecentWindow, now, EvalRules.PreviewCalls, cancellationToken);
        var previewed = calls.Select(call =>
        {
            var verdict = RuleChecks.Run([evaluator], SpanKind.Llm, call.Name, call.Model, call.Output);
            return new EvalPreviewCall(
                TraceIds.FormatTraceId(call.TraceId),
                TraceIds.FormatSpanId(call.SpanId),
                call.Name,
                call.Model,
                call.StartedAt,
                verdict.Count == 0 ? null : verdict[0].Outcome.Passed,
                verdict.Count == 0 ? "Stored without its reply, so it is not checked." : verdict[0].Outcome.Reason);
        }).ToList();
        return TypedResults.Ok(new EvalPreviewResponse(previewed));
    }

    /// <summary>
    /// Checks up to <see cref="EvalRules.RecentCalls"/> matching calls of the last
    /// week with a saved evaluator, enabled or not, and stores the results, replacing
    /// earlier ones on the same calls.
    /// </summary>
    private static async Task<IResult> CheckRecentAsync(
        Guid projectId,
        Guid evaluatorId,
        ClaimsPrincipal principal,
        PulseDbContext db,
        EvalStore store,
        AuditLog audit,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (TenantAccess.Deny(await TenantAccess.ProjectRoleAsync(db, principal, projectId, cancellationToken), ownerOnly: true) is { } denied)
        {
            return denied;
        }

        var evaluator = await db.Evaluators.AsNoTracking().SingleOrDefaultAsync(e => e.Id == evaluatorId && e.ProjectId == projectId, cancellationToken);
        if (evaluator?.Kind == JudgeRules.Kind)
        {
            return DashboardProblems.Result(JudgeGradesNewCalls());
        }

        if (evaluator is null || !EvalRules.TryParse(evaluator.Rule, out var rule) || EvalRules.Problem(rule, evaluator.Value) is not null)
        {
            return DashboardProblems.Result(DashboardProblems.NotFound());
        }

        var check = new RuleEvaluator(evaluator.Id, evaluator.SpanName, evaluator.Model, EvalCheck.Create(rule, evaluator.Value));
        var now = time.GetUtcNow();
        var since = now - EvalRules.RecentWindow;
        var calls = await store.RecentCallsAsync(projectId, evaluator.SpanName, evaluator.Model, since, now, EvalRules.RecentCalls, cancellationToken);
        var results = new List<(RecentCall Call, EvalOutcome Outcome)>();
        foreach (var call in calls)
        {
            if (RuleChecks.Run([check], SpanKind.Llm, call.Name, call.Model, call.Output) is [var verdict])
            {
                results.Add((call, verdict.Outcome));
            }
        }

        await store.StoreAsync(projectId, evaluator.Id, results, now, cancellationToken);
        var actor = AuditActor.User(DashboardClaims.SignedInUserId(principal));
        await audit.InTransactionAsync(async () =>
        {
            await audit.AppendForProjectAsync(projectId, actor, AuditEvents.EvaluatorCheckedRecent(evaluator, results.Count, since), cancellationToken);
            return true;
        }, cancellationToken);

        return TypedResults.Ok(new EvalCheckedResponse(results.Count, results.Count(r => r.Outcome.Passed), calls.Count - results.Count));
    }

    /// <summary>An evaluator's most recent results, newest first; <c>failed=true</c> lists only failures.</summary>
    private static async Task<IResult> ResultsAsync(
        Guid projectId,
        Guid evaluatorId,
        bool? failed,
        int? days,
        ClaimsPrincipal principal,
        PulseDbContext db,
        EvalStore store,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (TenantAccess.Deny(await TenantAccess.ProjectRoleAsync(db, principal, projectId, cancellationToken), ownerOnly: false) is { } denied)
        {
            return denied;
        }

        if (days is { } asked && asked is < 1 or > MaxDays)
        {
            return Invalid("days", $"From 1 to {MaxDays}.");
        }

        if (!await db.Evaluators.AnyAsync(e => e.Id == evaluatorId && e.ProjectId == projectId, cancellationToken))
        {
            return DashboardProblems.Result(DashboardProblems.NotFound());
        }

        var now = time.GetUtcNow();
        var results = await store.ResultsAsync(projectId, evaluatorId, failed ?? false, StartOfDays(now, days ?? DefaultDays), now, MaxResults, cancellationToken);
        return TypedResults.Ok(new EvalResultsResponse([.. results.Select(r => new EvalResultView(
            TraceIds.FormatTraceId(r.TraceId),
            TraceIds.FormatSpanId(r.SpanId),
            r.SpanName,
            r.Model,
            r.StartedAt,
            r.Passed,
            r.Reason,
            r.EvaluatedAt))]));
    }

    /// <summary>
    /// The start of the first of the last <paramref name="days"/> UTC days, today
    /// included: a window of whole days, as the tallies are counted by day.
    /// </summary>
    internal static DateTimeOffset StartOfDays(DateTimeOffset now, int days) =>
        new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero).AddDays(1 - days);

    /// <summary>
    /// What is wrong with the request, or <see langword="null"/> with its settings
    /// read; <paramref name="defaultKind"/> is the kind when the request leaves it out.
    /// </summary>
    private static IResult? Validate(EvaluatorRequest? body, bool requireName, string defaultKind, out Settings settings)
    {
        settings = null!;
        if (body is null)
        {
            return Invalid("rule", "A request body is required.");
        }

        if (requireName && EvalRules.NameProblem(body.Name) is { } nameProblem)
        {
            return Invalid("name", nameProblem);
        }

        var problem = (body.Kind ?? defaultKind) switch
        {
            RuleKind => RuleProblem(body, out settings),
            JudgeRules.Kind => JudgeProblem(body, out settings),
            _ => Invalid("kind", $"One of {RuleKind}, {JudgeRules.Kind}."),
        };
        if (problem is not null)
        {
            return problem;
        }

        if (EvalRules.FilterProblem(body.SpanName, null) is { } spanNameProblem)
        {
            return Invalid("spanName", spanNameProblem);
        }

        return EvalRules.FilterProblem(null, body.Model) is { } modelProblem ? Invalid("model", modelProblem) : null;
    }

    private static IResult? RuleProblem(EvaluatorRequest body, out Settings settings)
    {
        settings = null!;
        if (!EvalRules.TryParse(body.Rule, out var rule))
        {
            return Invalid("rule", $"One of {string.Join(", ", EvalRules.Names)}.");
        }

        if (EvalRules.Problem(rule, body.Value) is { } valueProblem)
        {
            return Invalid("value", valueProblem);
        }

        var judgeSetting = body.Criterion is not null ? "criterion"
            : body.JudgeProvider is not null ? "judgeProvider"
            : body.JudgeModel is not null ? "judgeModel"
            : body.SamplePercent is not null ? "samplePercent"
            : body.DailyLimit is not null ? "dailyLimit"
            : null;
        if (judgeSetting is not null)
        {
            return Invalid(judgeSetting, "Only a judge has this setting.");
        }

        settings = new Settings(RuleKind, rule, body.Value, null, null, null, null, null);
        return null;
    }

    private static IResult? JudgeProblem(EvaluatorRequest body, out Settings settings)
    {
        settings = null!;
        if (body.Rule is not null || body.Value is not null)
        {
            return Invalid(body.Rule is not null ? "rule" : "value", "A judge has a criterion instead of a rule.");
        }

        if (JudgeRules.CriterionProblem(body.Criterion) is { } criterionProblem)
        {
            return Invalid("criterion", criterionProblem);
        }

        if (JudgeRules.ProviderProblem(body.JudgeProvider) is { } providerProblem)
        {
            return Invalid("judgeProvider", providerProblem);
        }

        if (JudgeRules.ModelProblem(body.JudgeModel) is { } modelProblem)
        {
            return Invalid("judgeModel", modelProblem);
        }

        var samplePercent = body.SamplePercent ?? JudgeRules.DefaultSamplePercent;
        if (JudgeRules.SamplePercentProblem(samplePercent) is { } sampleProblem)
        {
            return Invalid("samplePercent", sampleProblem);
        }

        var dailyLimit = body.DailyLimit ?? JudgeRules.DefaultDailyLimit;
        if (JudgeRules.DailyLimitProblem(dailyLimit) is { } limitProblem)
        {
            return Invalid("dailyLimit", limitProblem);
        }

        settings = new Settings(JudgeRules.Kind, default, null, body.Criterion!.Trim(), body.JudgeProvider, body.JudgeModel, samplePercent, dailyLimit);
        return null;
    }

    /// <summary>
    /// An enabled judge calls its provider with the project's own key, so it cannot
    /// be saved without one; a turned-off judge can, so an owner can always stop it.
    /// </summary>
    private static async Task<IResult?> KeyProblemAsync(
        PulseDbContext db, Guid projectId, Settings settings, bool enabled, CancellationToken cancellationToken)
    {
        if (!settings.IsJudge || !enabled)
        {
            return null;
        }

        var provider = settings.JudgeProvider!;
        if (await db.ProviderKeys.AnyAsync(k => k.ProjectId == projectId && k.Provider == provider, cancellationToken))
        {
            return null;
        }

        var name = provider == ReplayProviders.OpenAi ? "OpenAI" : "Anthropic";
        return DashboardProblems.Result(DashboardProblems.Create(
            StatusCodes.Status409Conflict,
            "provider_key_missing",
            $"No {name} key.",
            $"A judge calls {name} with the project's own key. An owner adds one in the project's settings."));
    }

    private static ProblemDetails JudgeGradesNewCalls() => DashboardProblems.Create(
        StatusCodes.Status409Conflict,
        "judge_grades_new_calls",
        "A judge grades new calls only.",
        "Checking recent calls would spend up to 500 calls of the project's credits at once. A judge grades a sample of new calls instead.");

    private static void Apply(Evaluator evaluator, EvaluatorRequest body, Settings settings, bool enabled)
    {
        evaluator.Rule = settings.Kind == RuleKind ? EvalRules.Name(settings.ParsedRule) : null;
        evaluator.Value = settings.Value;
        evaluator.SpanName = body.SpanName;
        evaluator.Model = body.Model;
        evaluator.Criterion = settings.Criterion;
        evaluator.JudgeProvider = settings.JudgeProvider;
        evaluator.JudgeModel = settings.JudgeModel;
        evaluator.SamplePercent = settings.SamplePercent;
        evaluator.DailyLimit = settings.DailyLimit;
        evaluator.Enabled = enabled;
    }

    private static bool SameSettings(Evaluator a, Evaluator b) =>
        a.Name == b.Name && a.Rule == b.Rule && a.Value == b.Value && a.SpanName == b.SpanName && a.Model == b.Model && a.Enabled == b.Enabled
        && a.Criterion == b.Criterion && a.JudgeProvider == b.JudgeProvider && a.JudgeModel == b.JudgeModel
        && a.SamplePercent == b.SamplePercent && a.DailyLimit == b.DailyLimit;

    private static Evaluator Copy(Evaluator evaluator) => new()
    {
        Id = evaluator.Id,
        ProjectId = evaluator.ProjectId,
        Name = evaluator.Name,
        Kind = evaluator.Kind,
        Rule = evaluator.Rule,
        Value = evaluator.Value,
        SpanName = evaluator.SpanName,
        Model = evaluator.Model,
        Criterion = evaluator.Criterion,
        JudgeProvider = evaluator.JudgeProvider,
        JudgeModel = evaluator.JudgeModel,
        SamplePercent = evaluator.SamplePercent,
        DailyLimit = evaluator.DailyLimit,
        LastError = evaluator.LastError,
        LastErrorAt = evaluator.LastErrorAt,
        Enabled = evaluator.Enabled,
        CreatedAt = evaluator.CreatedAt,
        UpdatedAt = evaluator.UpdatedAt,
    };

    private static IResult Invalid(string field, string message) =>
        DashboardProblems.Result(DashboardProblems.ValidationFailed(field, message));

    private static EvaluatorView ToView(Evaluator evaluator) => new(
        evaluator.Id,
        evaluator.Name,
        evaluator.Kind,
        evaluator.Rule,
        evaluator.Value,
        evaluator.SpanName,
        evaluator.Model,
        evaluator.Enabled,
        evaluator.CreatedAt,
        evaluator.UpdatedAt,
        evaluator.Criterion,
        evaluator.JudgeProvider,
        evaluator.JudgeModel,
        evaluator.SamplePercent,
        evaluator.DailyLimit,
        evaluator.LastError,
        evaluator.LastErrorAt);

    /// <summary>A request's settings once checked: a rule's, or a judge's.</summary>
    private sealed record Settings(
        string Kind, EvalRule ParsedRule, string? Value, string? Criterion, string? JudgeProvider, string? JudgeModel, int? SamplePercent, int? DailyLimit)
    {
        public bool IsJudge => Kind == JudgeRules.Kind;
    }
}
