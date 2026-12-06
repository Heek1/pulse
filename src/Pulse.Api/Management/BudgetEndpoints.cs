using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Pulse.Api.Auth;
using Pulse.Core.Budgets;
using Pulse.Data;
using Pulse.Data.Audit;
using Pulse.Data.Budgets;
using StackExchange.Redis;

namespace Pulse.Api.Management;

/// <summary>A project's budget, where its spend stands and where it is heading (docs/decisions/0026).</summary>
internal static partial class BudgetEndpoints
{
    public static void Map(RouteGroupBuilder v1)
    {
        v1.MapGet("/projects/{projectId:guid}/budget", GetAsync);
        v1.MapPut("/projects/{projectId:guid}/budget", SaveAsync);
        v1.MapDelete("/projects/{projectId:guid}/budget", RemoveAsync);
    }

    /// <summary>The budget, if any, and the forecast, which members see even without one.</summary>
    private static async Task<IResult> GetAsync(
        Guid projectId,
        ClaimsPrincipal principal,
        PulseDbContext db,
        BudgetEvaluator evaluator,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (TenantAccess.Deny(await TenantAccess.ProjectRoleAsync(db, principal, projectId, cancellationToken), ownerOnly: false) is { } denied)
        {
            return denied;
        }

        var stored = await db.Budgets.AsNoTracking().SingleOrDefaultAsync(b => b.ProjectId == projectId, cancellationToken);
        var budget = stored is null ? null : BudgetSettings.From(stored);
        var status = await evaluator.EvaluateAsync(projectId, budget?.DailyUsd, budget?.MonthlyUsd, time.GetUtcNow(), cancellationToken);
        return TypedResults.Ok(ToResponse(budget, status));
    }

    /// <summary>Sets the budget, evaluates it and publishes the guard state at once.</summary>
    private static async Task<IResult> SaveAsync(
        Guid projectId,
        BudgetRequest? body,
        ClaimsPrincipal principal,
        PulseDbContext db,
        AuditLog audit,
        BudgetEvaluator evaluator,
        GuardStateCache guard,
        TimeProvider time,
        ILogger<ManagementLog> logger,
        CancellationToken cancellationToken)
    {
        if (TenantAccess.Deny(await TenantAccess.ProjectRoleAsync(db, principal, projectId, cancellationToken), ownerOnly: true) is { } denied)
        {
            return denied;
        }

        if (Validate(body, out var policy) is { } invalid)
        {
            return invalid;
        }

        var now = time.GetUtcNow();
        var budget = new BudgetSettings(body!.MonthlyUsd, body.DailyUsd, policy, body.Downgrades ?? [], now);
        var stored = await db.Budgets.AsNoTracking().SingleOrDefaultAsync(b => b.ProjectId == projectId, cancellationToken);
        if (stored is not null && Same(BudgetSettings.From(stored), budget))
        {
            budget = budget with { UpdatedAt = stored.UpdatedAt };
        }
        else
        {
            var policyName = BudgetRules.Name(policy);
            var downgrades = BudgetSettings.SerializeDowngrades(budget.Downgrades);
            var actor = AuditActor.User(DashboardClaims.SignedInUserId(principal));
            await audit.InTransactionAsync(async () =>
            {
                await db.Database.ExecuteSqlAsync(
                    $"""
                    INSERT INTO budgets (project_id, monthly_usd, daily_usd, policy, downgrades, updated_at)
                    VALUES ({projectId}, {budget.MonthlyUsd}, {budget.DailyUsd}, {policyName}, CAST({downgrades} AS jsonb), {now})
                    ON CONFLICT (project_id) DO UPDATE SET
                        monthly_usd = EXCLUDED.monthly_usd,
                        daily_usd = EXCLUDED.daily_usd,
                        policy = EXCLUDED.policy,
                        downgrades = EXCLUDED.downgrades,
                        updated_at = EXCLUDED.updated_at
                    """,
                    cancellationToken);
                return await audit.AppendForProjectAsync(projectId, actor, AuditEvents.BudgetUpdated(projectId, budget), cancellationToken);
            }, cancellationToken);
        }

        var status = await evaluator.EvaluateAsync(projectId, budget.DailyUsd, budget.MonthlyUsd, now, cancellationToken);
        try
        {
            await guard.WriteAsync(projectId, GuardState.From(budget.Policy, budget.Downgrades, status));
        }
        catch (RedisException exception)
        {
            LogGuardNotPublished(logger, exception, projectId); // the worker publishes it within a round
        }

        return TypedResults.Ok(ToResponse(budget, status));
    }

    /// <summary>Removes the budget; the SDK stops applying a policy at its next refresh.</summary>
    private static async Task<IResult> RemoveAsync(
        Guid projectId,
        ClaimsPrincipal principal,
        PulseDbContext db,
        AuditLog audit,
        GuardStateCache guard,
        ILogger<ManagementLog> logger,
        CancellationToken cancellationToken)
    {
        if (TenantAccess.Deny(await TenantAccess.ProjectRoleAsync(db, principal, projectId, cancellationToken), ownerOnly: true) is { } denied)
        {
            return denied;
        }

        var actor = AuditActor.User(DashboardClaims.SignedInUserId(principal));
        await audit.InTransactionAsync(async () =>
        {
            var removed = await db.Database.ExecuteSqlAsync($"DELETE FROM budgets WHERE project_id = {projectId}", cancellationToken);
            return removed == 0 ? null : await audit.AppendForProjectAsync(projectId, actor, AuditEvents.BudgetRemoved(projectId), cancellationToken);
        }, cancellationToken);

        try
        {
            await guard.RemoveAsync(projectId);
        }
        catch (RedisException exception)
        {
            LogGuardNotPublished(logger, exception, projectId); // the entry expires on its own
        }

        return TypedResults.NoContent();
    }

    private static IResult? Validate(BudgetRequest? body, out BudgetPolicy policy)
    {
        if (!BudgetRules.TryParsePolicy(body?.Policy, out policy))
        {
            return Invalid("policy", "One of warn, downgrade or block.");
        }

        if (body!.MonthlyUsd is null && body.DailyUsd is null)
        {
            return Invalid("monthlyUsd", "Set a monthly limit, a daily limit, or both.");
        }

        foreach (var (field, value) in new[] { ("monthlyUsd", body.MonthlyUsd), ("dailyUsd", body.DailyUsd) })
        {
            if (value is { } limit && !BudgetRules.IsValidLimit(limit))
            {
                return Invalid(field, "From 0.01 to 1000000 US dollars, in whole cents.");
            }
        }

        var downgrades = body.Downgrades ?? [];
        if (BudgetRules.DowngradeProblem(downgrades) is { } problem)
        {
            return Invalid("downgrades", problem);
        }

        return policy == BudgetPolicy.Downgrade && downgrades.Count == 0
            ? Invalid("downgrades", "A downgrade policy needs at least one pair.")
            : null;
    }

    private static bool Same(BudgetSettings a, BudgetSettings b) =>
        a.MonthlyUsd == b.MonthlyUsd && a.DailyUsd == b.DailyUsd && a.Policy == b.Policy && a.Downgrades.SequenceEqual(b.Downgrades);

    private static IResult Invalid(string field, string message) =>
        DashboardProblems.Result(DashboardProblems.ValidationFailed(field, message));

    private static BudgetResponse ToResponse(BudgetSettings? budget, BudgetStatus status) => new(
        budget is null
            ? null
            : new BudgetView(budget.MonthlyUsd, budget.DailyUsd, BudgetRules.Name(budget.Policy), budget.Downgrades, budget.UpdatedAt),
        new BudgetStatusView(
            status.EvaluatedAt,
            BudgetRules.Name(status.State),
            status.Period is { } period ? BudgetRules.Name(period) : null,
            ToView(status.Day),
            ToView(status.Month)));

    private static PeriodView ToView(PeriodStatus period) => new(
        period.Forecast.Start,
        period.Forecast.End,
        period.Forecast.SpentUsd,
        period.LimitUsd,
        BudgetRules.Name(period.State),
        period.Forecast.LowUsd,
        period.Forecast.MidUsd,
        period.Forecast.HighUsd,
        period.Actual,
        period.Forecast.Cone);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not update the budget guard state of project {ProjectId} in Redis")]
    private static partial void LogGuardNotPublished(ILogger logger, Exception exception, Guid projectId);
}
