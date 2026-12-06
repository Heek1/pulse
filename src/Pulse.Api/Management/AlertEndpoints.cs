using System.Security.Claims;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Pulse.Api.Auth;
using Pulse.Core.Alerts;
using Pulse.Core.Tenancy;
using Pulse.Data;
using Pulse.Data.Alerts;
using Pulse.Data.Audit;
using Pulse.Data.Entities;

namespace Pulse.Api.Management;

/// <summary>
/// A project's alert rules, their events and their webhook deliveries
/// (docs/decisions/0028). Members read them; owners change them. The API never
/// sends a webhook: a test, like every other delivery, is queued for the workers.
/// </summary>
internal static class AlertEndpoints
{
    /// <summary>Events are listed from this far back, along with any still open.</summary>
    public static readonly TimeSpan EventHistory = TimeSpan.FromDays(30);

    public const int MaxEvents = 100;

    public const int MaxDeliveries = 100;

    /// <summary>Test deliveries one rule may queue in an hour.</summary>
    public const int TestsPerHour = 5;

    public static void Map(RouteGroupBuilder v1)
    {
        v1.MapGet("/projects/{projectId:guid}/alerts", ListAsync);
        v1.MapPost("/projects/{projectId:guid}/alerts", CreateAsync);
        v1.MapPut("/projects/{projectId:guid}/alerts/{ruleId:guid}", UpdateAsync);
        v1.MapDelete("/projects/{projectId:guid}/alerts/{ruleId:guid}", RemoveAsync);
        v1.MapPost("/projects/{projectId:guid}/alerts/{ruleId:guid}/secret", RotateSecretAsync);
        v1.MapPost("/projects/{projectId:guid}/alerts/{ruleId:guid}/test", SendTestAsync);
    }

    private static async Task<IResult> ListAsync(
        Guid projectId,
        ClaimsPrincipal principal,
        PulseDbContext db,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        var role = await TenantAccess.ProjectRoleAsync(db, principal, projectId, cancellationToken);
        if (TenantAccess.Deny(role, ownerOnly: false) is { } denied)
        {
            return denied;
        }

        var since = time.GetUtcNow() - EventHistory;
        var rules = await db.AlertRules.AsNoTracking()
            .Where(r => r.ProjectId == projectId)
            .OrderBy(r => r.CreatedAt)
            .ThenBy(r => r.Id)
            .ToListAsync(cancellationToken);
        var events = await db.AlertEvents.AsNoTracking()
            .Where(e => e.ProjectId == projectId && (e.FiredAt >= since || e.ResolvedAt == null))
            .OrderByDescending(e => e.FiredAt)
            .Take(MaxEvents)
            .Select(e => new AlertEventView(e.Id, e.RuleId, e.FiredAt, e.FiredValue, e.ResolvedAt, e.ResolvedValue))
            .ToListAsync(cancellationToken);
        var deliveries = await db.AlertDeliveries.AsNoTracking()
            .Where(d => d.ProjectId == projectId)
            .OrderByDescending(d => d.CreatedAt)
            .ThenByDescending(d => d.Id)
            .Take(MaxDeliveries)
            .Select(d => new AlertDeliveryView(
                d.Id, d.RuleId, d.EventId, d.Kind, d.Status, d.Attempts, d.CreatedAt, d.LastAttemptAt, d.NextAttemptAt, d.LastStatusCode, d.LastError))
            .ToListAsync(cancellationToken);

        var owner = role == MembershipRole.Owner;
        return TypedResults.Ok(new AlertsResponse([.. rules.Select(r => ToView(r, owner))], events, deliveries, AlertRules.MaxRulesPerProject));
    }

    /// <summary>Adds a rule and its signing secret, which this response shows for the only time.</summary>
    private static async Task<IResult> CreateAsync(
        Guid projectId,
        AlertRuleRequest? body,
        ClaimsPrincipal principal,
        PulseDbContext db,
        AuditLog audit,
        AlertSecrets secrets,
        WebhookAddressPolicy policy,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (TenantAccess.Deny(await TenantAccess.ProjectRoleAsync(db, principal, projectId, cancellationToken), ownerOnly: true) is { } denied)
        {
            return denied;
        }

        if (Validate(body, policy) is { } invalid)
        {
            return invalid;
        }

        var now = time.GetUtcNow();
        var secret = WebhookSignature.NewSecret();
        var rule = new AlertRule
        {
            Id = Guid.CreateVersion7(now),
            ProjectId = projectId,
            Name = body!.Name!.Trim(),
            Metric = body.Metric!,
            Comparison = body.Comparison!,
            Threshold = body.Threshold!.Value,
            WindowMinutes = body.WindowMinutes!.Value,
            WebhookUrl = body.WebhookUrl!.Trim(),
            SecretProtected = secrets.Protect(secret),
            Enabled = body.Enabled ?? true,
            State = AlertRules.Name(AlertState.Ok),
            StateSince = now,
            CreatedAt = now,
            UpdatedAt = now,
        };

        var actor = AuditActor.User(DashboardClaims.SignedInUserId(principal));
        var created = await audit.InTransactionAsync(async () =>
        {
            // The project row is the lock that keeps two requests from both adding the twentieth rule.
            await db.Database.ExecuteSqlAsync($"SELECT 1 FROM projects WHERE id = {projectId} FOR UPDATE", cancellationToken);
            if (await db.AlertRules.CountAsync(r => r.ProjectId == projectId, cancellationToken) >= AlertRules.MaxRulesPerProject)
            {
                return false;
            }

            db.AlertRules.Add(rule);
            await db.SaveChangesAsync(cancellationToken);
            await audit.AppendForProjectAsync(projectId, actor, AuditEvents.AlertCreated(rule), cancellationToken);
            return true;
        }, cancellationToken);

        return created
            ? TypedResults.Created($"/v1/projects/{projectId}/alerts/{rule.Id}", new AlertSecretResponse(ToView(rule, owner: true), secret))
            : DashboardProblems.Result(DashboardProblems.LimitReached("alert rules per project", AlertRules.MaxRulesPerProject));
    }

    /// <summary>
    /// Replaces a rule's settings. Turning off, or changing the condition of, a
    /// firing rule closes its event and queues a "resolved" webhook, so a
    /// receiver is not left with an incident that never ends; the rule is then
    /// evaluated afresh in the workers' next round.
    /// </summary>
    private static async Task<IResult> UpdateAsync(
        Guid projectId,
        Guid ruleId,
        AlertRuleRequest? body,
        ClaimsPrincipal principal,
        PulseDbContext db,
        AuditLog audit,
        WebhookAddressPolicy policy,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (TenantAccess.Deny(await TenantAccess.ProjectRoleAsync(db, principal, projectId, cancellationToken), ownerOnly: true) is { } denied)
        {
            return denied;
        }

        if (Validate(body, policy) is { } invalid)
        {
            return invalid;
        }

        var now = time.GetUtcNow();
        var actor = AuditActor.User(DashboardClaims.SignedInUserId(principal));
        var saved = await audit.InTransactionAsync(async () =>
        {
            // Locked so the change and a worker's evaluation of the rule happen one after the other.
            var rule = (await db.AlertRules
                .FromSql($"SELECT * FROM alert_rules WHERE id = {ruleId} AND project_id = {projectId} FOR UPDATE")
                .ToListAsync(cancellationToken)).SingleOrDefault();
            if (rule is null)
            {
                return null;
            }

            var before = Copy(rule);
            rule.Name = body!.Name!.Trim();
            rule.Metric = body.Metric!;
            rule.Comparison = body.Comparison!;
            rule.Threshold = body.Threshold!.Value;
            rule.WindowMinutes = body.WindowMinutes!.Value;
            rule.WebhookUrl = body.WebhookUrl!.Trim();
            rule.Enabled = body.Enabled ?? rule.Enabled;

            var conditionChanged = rule.Metric != before.Metric || rule.Comparison != before.Comparison
                || rule.Threshold != before.Threshold || rule.WindowMinutes != before.WindowMinutes;
            if (conditionChanged || rule.Enabled != before.Enabled)
            {
                if (before.State == AlertRules.Name(AlertState.Firing))
                {
                    await ResolveAsync(db, before, now, cancellationToken);
                    rule.State = AlertRules.Name(AlertState.Ok);
                    rule.StateSince = now;
                }

                rule.LastValue = null;
                rule.EvaluatedAt = null;
            }

            if (SameSettings(before, rule))
            {
                return before; // nothing to save or record
            }

            rule.UpdatedAt = now;
            await db.SaveChangesAsync(cancellationToken);
            await audit.AppendForProjectAsync(projectId, actor, AuditEvents.AlertUpdated(before, rule), cancellationToken);
            return rule;
        }, cancellationToken);

        return saved is null
            ? DashboardProblems.Result(DashboardProblems.NotFound())
            : TypedResults.Ok(ToView(saved, owner: true));
    }

    /// <summary>Removes a rule with its events and deliveries; nothing more is sent for it.</summary>
    private static async Task<IResult> RemoveAsync(
        Guid projectId,
        Guid ruleId,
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
            var rule = await db.AlertRules.SingleOrDefaultAsync(r => r.Id == ruleId && r.ProjectId == projectId, cancellationToken);
            if (rule is null)
            {
                return false;
            }

            db.AlertRules.Remove(rule);
            await db.SaveChangesAsync(cancellationToken);
            await audit.AppendForProjectAsync(projectId, actor, AuditEvents.AlertRemoved(rule), cancellationToken);
            return true;
        }, cancellationToken);

        return TypedResults.NoContent();
    }

    /// <summary>A new signing secret, shown once; the old one stops working at once.</summary>
    private static async Task<IResult> RotateSecretAsync(
        Guid projectId,
        Guid ruleId,
        ClaimsPrincipal principal,
        PulseDbContext db,
        AuditLog audit,
        AlertSecrets secrets,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (TenantAccess.Deny(await TenantAccess.ProjectRoleAsync(db, principal, projectId, cancellationToken), ownerOnly: true) is { } denied)
        {
            return denied;
        }

        var secret = WebhookSignature.NewSecret();
        var actor = AuditActor.User(DashboardClaims.SignedInUserId(principal));
        var rotated = await audit.InTransactionAsync(async () =>
        {
            var rule = await db.AlertRules.SingleOrDefaultAsync(r => r.Id == ruleId && r.ProjectId == projectId, cancellationToken);
            if (rule is null)
            {
                return null;
            }

            rule.SecretProtected = secrets.Protect(secret);
            rule.UpdatedAt = time.GetUtcNow();
            await db.SaveChangesAsync(cancellationToken);
            await audit.AppendForProjectAsync(projectId, actor, AuditEvents.AlertSecretRotated(rule), cancellationToken);
            return rule;
        }, cancellationToken);

        return rotated is null
            ? DashboardProblems.Result(DashboardProblems.NotFound())
            : TypedResults.Ok(new AlertSecretResponse(ToView(rotated, owner: true), secret));
    }

    /// <summary>Queues an <c>alert.test</c> delivery; the deliveries list shows how it went.</summary>
    private static async Task<IResult> SendTestAsync(
        Guid projectId,
        Guid ruleId,
        ClaimsPrincipal principal,
        PulseDbContext db,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (TenantAccess.Deny(await TenantAccess.ProjectRoleAsync(db, principal, projectId, cancellationToken), ownerOnly: true) is { } denied)
        {
            return denied;
        }

        var rule = await db.AlertRules.AsNoTracking().SingleOrDefaultAsync(r => r.Id == ruleId && r.ProjectId == projectId, cancellationToken);
        if (rule is null)
        {
            return DashboardProblems.Result(DashboardProblems.NotFound());
        }

        var now = time.GetUtcNow();
        var test = AlertPayloads.Name(AlertDeliveryKind.Test);
        var hourAgo = now.AddHours(-1);
        var recent = await db.AlertDeliveries.CountAsync(d => d.RuleId == ruleId && d.Kind == test && d.CreatedAt > hourAgo, cancellationToken);
        if (recent >= TestsPerHour)
        {
            return DashboardProblems.Result(DashboardProblems.AlertTestsLimited(TestsPerHour));
        }

        var delivery = await QueueAsync(db, rule, AlertDeliveryKind.Test, null, null, null, null, now, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return TypedResults.Accepted((string?)null, new QueuedDelivery(delivery.Id));
    }

    /// <summary>Closes the rule's open event and queues the webhook that says so.</summary>
    private static async Task ResolveAsync(PulseDbContext db, AlertRule rule, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var open = await db.AlertEvents.SingleOrDefaultAsync(e => e.RuleId == rule.Id && e.ResolvedAt == null, cancellationToken);
        if (open is not null)
        {
            open.ResolvedAt = now;
            open.ResolvedValue = null;
        }

        await QueueAsync(db, rule, AlertDeliveryKind.Resolved, open?.Id, null, open?.FiredAt, now, now, cancellationToken);
    }

    private static async Task<AlertDelivery> QueueAsync(
        PulseDbContext db,
        AlertRule rule,
        AlertDeliveryKind kind,
        Guid? eventId,
        double? value,
        DateTimeOffset? firedAt,
        DateTimeOffset? resolvedAt,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var projectName = await db.Projects.Where(p => p.Id == rule.ProjectId).Select(p => p.Name).SingleAsync(cancellationToken);
        var id = Guid.CreateVersion7(now);
        var payload = AlertPayloads.Create(
            kind,
            id,
            now,
            new AlertPayloadProject(rule.ProjectId, projectName),
            new AlertPayloadRule(rule.Id, rule.Name, rule.Metric, rule.Comparison, rule.Threshold, rule.WindowMinutes),
            value,
            firedAt,
            resolvedAt);
        var delivery = new AlertDelivery
        {
            Id = id,
            RuleId = rule.Id,
            ProjectId = rule.ProjectId,
            EventId = eventId,
            Kind = AlertPayloads.Name(kind),
            Body = Encoding.UTF8.GetString(AlertPayloads.Serialize(payload)),
            Status = "pending",
            Attempts = 0,
            CreatedAt = now,
            NextAttemptAt = now,
        };
        db.AlertDeliveries.Add(delivery);
        return delivery;
    }

    private static IResult? Validate(AlertRuleRequest? body, WebhookAddressPolicy policy)
    {
        if (!AlertRules.IsValidName(body?.Name?.Trim()))
        {
            return Invalid("name", $"1 to {AlertRules.MaxNameLength} characters.");
        }

        if (!AlertRules.TryParseMetric(body!.Metric, out var metric))
        {
            return Invalid("metric", "One of error_rate, cost, p95_latency or calls.");
        }

        if (!AlertRules.TryParseComparison(body.Comparison, out _))
        {
            return Invalid("comparison", "One of above or below.");
        }

        if (body.Threshold is not { } threshold)
        {
            return Invalid("threshold", "A number is required.");
        }

        if (AlertRules.ThresholdProblem(metric, threshold) is { } thresholdProblem)
        {
            return Invalid("threshold", thresholdProblem);
        }

        if (body.WindowMinutes is not { } window || !AlertRules.IsValidWindow(window))
        {
            return Invalid("windowMinutes", $"From {AlertRules.MinWindowMinutes} to {AlertRules.MaxWindowMinutes} minutes.");
        }

        return policy.UrlProblem(body.WebhookUrl?.Trim(), out _) is { } urlProblem ? Invalid("webhookUrl", urlProblem) : null;
    }

    private static bool SameSettings(AlertRule a, AlertRule b) =>
        a.Name == b.Name && a.Metric == b.Metric && a.Comparison == b.Comparison && a.Threshold == b.Threshold
        && a.WindowMinutes == b.WindowMinutes && a.WebhookUrl == b.WebhookUrl && a.Enabled == b.Enabled;

    private static AlertRule Copy(AlertRule rule) => new()
    {
        Id = rule.Id,
        ProjectId = rule.ProjectId,
        Name = rule.Name,
        Metric = rule.Metric,
        Comparison = rule.Comparison,
        Threshold = rule.Threshold,
        WindowMinutes = rule.WindowMinutes,
        WebhookUrl = rule.WebhookUrl,
        SecretProtected = rule.SecretProtected,
        Enabled = rule.Enabled,
        State = rule.State,
        StateSince = rule.StateSince,
        LastValue = rule.LastValue,
        EvaluatedAt = rule.EvaluatedAt,
        CreatedAt = rule.CreatedAt,
        UpdatedAt = rule.UpdatedAt,
    };

    private static IResult Invalid(string field, string message) =>
        DashboardProblems.Result(DashboardProblems.ValidationFailed(field, message));

    /// <summary>The webhook's full URL goes to owners only: its path can hold a token.</summary>
    private static AlertRuleView ToView(AlertRule rule, bool owner) => new(
        rule.Id,
        rule.Name,
        rule.Metric,
        rule.Comparison,
        rule.Threshold,
        rule.WindowMinutes,
        owner ? rule.WebhookUrl : null,
        Uri.TryCreate(rule.WebhookUrl, UriKind.Absolute, out var url) ? url.Authority : string.Empty,
        rule.Enabled,
        rule.State,
        rule.StateSince,
        rule.LastValue,
        rule.EvaluatedAt,
        rule.CreatedAt,
        rule.UpdatedAt);
}
