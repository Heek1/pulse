using System.Globalization;
using Pulse.Core.Audit;
using Pulse.Core.Budgets;
using Pulse.Core.Feedback;
using Pulse.Core.Ingest;
using Pulse.Core.Query;
using Pulse.Data.Budgets;
using Pulse.Data.Entities;

namespace Pulse.Data.Audit;

/// <summary>Audit events for organisations and projects, with the same details wherever they happen.</summary>
public static class AuditEvents
{
    /// <summary>The longest details an entry stores (the <c>audit_entries.details</c> column).</summary>
    public const int MaxDetailsLength = 4096;

    public static AuditEvent OrganizationCreated(Organization organization)
    {
        ArgumentNullException.ThrowIfNull(organization);
        return new AuditEvent(AuditActions.OrganizationCreated, Details: new Dictionary<string, string> { ["name"] = organization.Name });
    }

    public static AuditEvent OrganizationRenamed(string previousName, string name) =>
        new(AuditActions.OrganizationRenamed, Details: new Dictionary<string, string> { ["name"] = name, ["previousName"] = previousName });

    public static AuditEvent ProjectCreated(Project project)
    {
        ArgumentNullException.ThrowIfNull(project);
        return new AuditEvent(
            AuditActions.ProjectCreated,
            project.Id,
            Details: new Dictionary<string, string>
            {
                ["name"] = project.Name,
                ["slug"] = project.Slug,
                ["retentionDays"] = project.RetentionDays.ToString(CultureInfo.InvariantCulture),
            });
    }

    /// <summary>A project's changed settings: only the values that changed, as they are now.</summary>
    public static AuditEvent ProjectUpdated(Guid projectId, IReadOnlyDictionary<string, string> changes) =>
        new(AuditActions.ProjectUpdated, projectId, Details: changes);

    /// <summary>A deleted project, named so the entry still reads after the project is gone (decision 0037).</summary>
    public static AuditEvent ProjectDeleted(Project project)
    {
        ArgumentNullException.ThrowIfNull(project);
        return new AuditEvent(
            AuditActions.ProjectDeleted,
            project.Id,
            Details: new Dictionary<string, string> { ["name"] = project.Name, ["slug"] = project.Slug });
    }

    /// <summary>
    /// A budget as it now is (decision 0026). The pairs are listed while they fit the
    /// entry's <see cref="MaxDetailsLength"/>, and counted otherwise.
    /// </summary>
    public static AuditEvent BudgetUpdated(Guid projectId, BudgetSettings budget)
    {
        ArgumentNullException.ThrowIfNull(budget);
        var details = new Dictionary<string, string> { ["policy"] = BudgetRules.Name(budget.Policy) };
        if (budget.MonthlyUsd is { } monthly)
        {
            details["monthlyUsd"] = Usd(monthly);
        }

        if (budget.DailyUsd is { } daily)
        {
            details["dailyUsd"] = Usd(daily);
        }

        if (budget.Downgrades.Count > 0)
        {
            details["downgrades"] = string.Join("; ", budget.Downgrades.Select(d => $"{d.Provider}/{d.From} to {d.To}"));
            if (AuditChain.Details(details).Length > MaxDetailsLength)
            {
                details["downgrades"] = string.Create(CultureInfo.InvariantCulture, $"{budget.Downgrades.Count} pairs");
            }
        }

        return new AuditEvent(AuditActions.BudgetUpdated, projectId, Details: details);
    }

    public static AuditEvent BudgetRemoved(Guid projectId) => new(AuditActions.BudgetRemoved, projectId);

    /// <summary>
    /// A new alert rule as it was saved (decision 0028). The webhook is recorded
    /// by its host only: a URL's path can hold a token, and every member reads the log.
    /// </summary>
    public static AuditEvent AlertCreated(AlertRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        return new AuditEvent(AuditActions.AlertCreated, rule.ProjectId, rule.Id.ToString(), AlertDetails(rule));
    }

    /// <summary>
    /// An alert rule's changed settings: only the values that changed, as they are
    /// now, and its name. A webhook moved to another path on the same host is
    /// recorded by that host too.
    /// </summary>
    public static AuditEvent AlertUpdated(AlertRule before, AlertRule after)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        var previous = AlertDetails(before);
        var details = AlertDetails(after)
            .Where(pair => pair.Key == "name"
                || (pair.Key == "webhookHost" && before.WebhookUrl != after.WebhookUrl)
                || previous[pair.Key] != pair.Value)
            .ToDictionary(pair => pair.Key, pair => pair.Value);
        return new AuditEvent(AuditActions.AlertUpdated, after.ProjectId, after.Id.ToString(), details);
    }

    public static AuditEvent AlertRemoved(AlertRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        return new AuditEvent(AuditActions.AlertRemoved, rule.ProjectId, rule.Id.ToString(), new Dictionary<string, string> { ["name"] = rule.Name });
    }

    public static AuditEvent AlertSecretRotated(AlertRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        return new AuditEvent(AuditActions.AlertSecretRotated, rule.ProjectId, rule.Id.ToString(), new Dictionary<string, string> { ["name"] = rule.Name });
    }

    /// <summary>
    /// An export of traces (decision 0031): the window, the filters as given, whether
    /// prompts and outputs were included, and whether it continued an earlier export.
    /// </summary>
    public static AuditEvent DataExported(Guid projectId, TraceFilter filter, bool content, bool continued)
    {
        ArgumentNullException.ThrowIfNull(filter);
        var details = new Dictionary<string, string>
        {
            ["from"] = filter.Window.From.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
            ["to"] = filter.Window.To.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
            ["content"] = content ? "true" : "false",
        };
        var filters = new List<string>();
        void Add(string name, string? value)
        {
            if (value is not null)
            {
                filters.Add($"{name}={value}");
            }
        }

        Add("status", filter.Status is { } status ? SpanWireNames.Format(status) : null);
        Add("provider", filter.Provider);
        Add("model", filter.Model);
        Add("prompt", filter.PromptName);
        Add("promptVersion", filter.PromptVersion);
        Add("user", filter.UserRef);
        Add("session", filter.SessionRef);
        Add("name", filter.NameContains);
        Add("tag", filter.Tags.Count > 0 ? string.Join(",", filter.Tags) : null);
        Add("minDurationMs", filter.MinDuration is { } duration ? ((long)duration.TotalMilliseconds).ToString(CultureInfo.InvariantCulture) : null);
        Add("minCostUsd", filter.MinCostUsd?.ToString(CultureInfo.InvariantCulture));
        Add("feedback", filter.Feedback is { } feedback ? FeedbackWireNames.FormatFilter(feedback) : null);
        if (filters.Count > 0)
        {
            details["filters"] = string.Join("; ", filters);
        }

        if (continued)
        {
            details["continued"] = "true";
        }

        return new AuditEvent(AuditActions.DataExported, projectId, Details: details);
    }

    /// <summary>A provider key set for a project (decision 0035): which provider, and whether it replaced one. Never the key or its hint.</summary>
    public static AuditEvent ProviderKeySet(Guid projectId, string provider, bool replaced) => new(
        AuditActions.ProviderKeySet,
        projectId,
        provider,
        new Dictionary<string, string> { ["provider"] = provider, ["replaced"] = replaced ? "true" : "false" });

    public static AuditEvent ProviderKeyRemoved(Guid projectId, string provider) => new(
        AuditActions.ProviderKeyRemoved,
        projectId,
        provider,
        new Dictionary<string, string> { ["provider"] = provider });

    /// <summary>
    /// A replay about to call a provider with the project's key (decision 0035): the span,
    /// the provider and model, the token limit and whether the prompt was edited. Never
    /// the prompt, the output or the key.
    /// </summary>
    public static AuditEvent ReplayRun(Guid projectId, string traceId, string spanId, string provider, string model, int maxTokens, bool edited) => new(
        AuditActions.ReplayRun,
        projectId,
        spanId,
        new Dictionary<string, string>
        {
            ["traceId"] = traceId,
            ["spanId"] = spanId,
            ["provider"] = provider,
            ["model"] = model,
            ["maxTokens"] = maxTokens.ToString(CultureInfo.InvariantCulture),
            ["edited"] = edited ? "true" : "false",
        });

    /// <summary>Dead letters an owner sent back to the ingest stream (decision 0041): how many, and their spans. Never their content.</summary>
    public static AuditEvent DeadLettersRetried(Guid projectId, int count, int spans) => new(
        AuditActions.DeadLettersRetried,
        projectId,
        Details: new Dictionary<string, string>
        {
            ["count"] = count.ToString(CultureInfo.InvariantCulture),
            ["spans"] = spans.ToString(CultureInfo.InvariantCulture),
        });

    /// <summary>Dead letters an owner deleted (decision 0041): how many, and how many uncounted ones were forgotten with them.</summary>
    public static AuditEvent DeadLettersDeleted(Guid projectId, int count, long notKept)
    {
        var details = new Dictionary<string, string> { ["count"] = count.ToString(CultureInfo.InvariantCulture) };
        if (notKept > 0)
        {
            details["notKept"] = notKept.ToString(CultureInfo.InvariantCulture);
        }

        return new AuditEvent(AuditActions.DeadLettersDeleted, projectId, Details: details);
    }

    /// <summary>A new evaluator as it was saved (decision 0044): its rule or its judge's settings, and its filters.</summary>
    public static AuditEvent EvaluatorCreated(Evaluator evaluator)
    {
        ArgumentNullException.ThrowIfNull(evaluator);
        return new AuditEvent(AuditActions.EvaluatorCreated, evaluator.ProjectId, evaluator.Id.ToString(), EvaluatorDetails(evaluator));
    }

    /// <summary>An evaluator's changed settings: only the values that changed, as they are now (empty when cleared), and its name.</summary>
    public static AuditEvent EvaluatorUpdated(Evaluator before, Evaluator after)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        var previous = EvaluatorDetails(before);
        var current = EvaluatorDetails(after);
        var details = current
            .Where(pair => pair.Key == "name" || !previous.TryGetValue(pair.Key, out var was) || was != pair.Value)
            .ToDictionary(pair => pair.Key, pair => pair.Value);
        foreach (var key in previous.Keys.Where(key => !current.ContainsKey(key)))
        {
            details[key] = string.Empty; // a value or filter that was cleared
        }

        return new AuditEvent(AuditActions.EvaluatorUpdated, after.ProjectId, after.Id.ToString(), details);
    }

    public static AuditEvent EvaluatorRemoved(Evaluator evaluator)
    {
        ArgumentNullException.ThrowIfNull(evaluator);
        return new AuditEvent(
            AuditActions.EvaluatorRemoved, evaluator.ProjectId, evaluator.Id.ToString(), new Dictionary<string, string> { ["name"] = evaluator.Name });
    }

    /// <summary>Recent calls checked with an evaluator: how many, and from when.</summary>
    public static AuditEvent EvaluatorCheckedRecent(Evaluator evaluator, int checkedCalls, DateTimeOffset since)
    {
        ArgumentNullException.ThrowIfNull(evaluator);
        return new AuditEvent(
            AuditActions.EvaluatorCheckedRecent,
            evaluator.ProjectId,
            evaluator.Id.ToString(),
            new Dictionary<string, string>
            {
                ["name"] = evaluator.Name,
                ["calls"] = checkedCalls.ToString(CultureInfo.InvariantCulture),
                ["since"] = since.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
            });
    }

    /// <summary>An evaluator's settings; the optional ones only when set.</summary>
    private static Dictionary<string, string> EvaluatorDetails(Evaluator evaluator)
    {
        var details = new Dictionary<string, string>
        {
            ["name"] = evaluator.Name,
            ["kind"] = evaluator.Kind,
            ["enabled"] = evaluator.Enabled ? "true" : "false",
        };
        foreach (var (key, value) in (ReadOnlySpan<(string, string?)>)[
            ("rule", evaluator.Rule),
            ("value", evaluator.Value),
            ("spanName", evaluator.SpanName),
            ("model", evaluator.Model),
            ("criterion", evaluator.Criterion),
            ("judgeProvider", evaluator.JudgeProvider),
            ("judgeModel", evaluator.JudgeModel),
            ("samplePercent", evaluator.SamplePercent?.ToString(CultureInfo.InvariantCulture)),
            ("dailyLimit", evaluator.DailyLimit?.ToString(CultureInfo.InvariantCulture))])
        {
            if (value is not null)
            {
                details[key] = value;
            }
        }

        return details;
    }

    private static Dictionary<string, string> AlertDetails(AlertRule rule) => new()
    {
        ["name"] = rule.Name,
        ["metric"] = rule.Metric,
        ["comparison"] = rule.Comparison,
        ["threshold"] = rule.Threshold.ToString(CultureInfo.InvariantCulture),
        ["windowMinutes"] = rule.WindowMinutes.ToString(CultureInfo.InvariantCulture),
        ["webhookHost"] = Uri.TryCreate(rule.WebhookUrl, UriKind.Absolute, out var url) ? url.Authority : string.Empty,
        ["enabled"] = rule.Enabled ? "true" : "false",
    };

    private static string Usd(decimal value) => value.ToString("0.00", CultureInfo.InvariantCulture);
}
