using System.Globalization;
using System.Text;
using Pulse.Core.Budgets;
using Pulse.Core.Tenancy;

namespace Pulse.Api.Management;

internal sealed record OrganizationView(Guid Id, string Name, string Role, DateTimeOffset CreatedAt);

internal sealed record MemberView(Guid UserId, string Login, string? Name, string? AvatarUrl, string Role, DateTimeOffset JoinedAt);

internal sealed record ProjectView(Guid Id, Guid OrganizationId, string Name, string Slug, short RetentionDays, DateTimeOffset CreatedAt);

internal sealed record ApiKeyView(Guid Id, string Name, string Prefix, DateTimeOffset CreatedAt, DateTimeOffset? LastUsedAt, DateTimeOffset? RevokedAt);

/// <summary>The only response that ever contains a full key.</summary>
internal sealed record CreatedApiKey(Guid Id, string Name, string Prefix, string Key)
{
    public override string ToString() => $"CreatedApiKey {{ Id = {Id}, Prefix = {Prefix} }}";
}

internal sealed record NameRequest(string? Name);

internal sealed record CreateProjectRequest(string? Name, string? Slug, int? RetentionDays);

internal sealed record UpdateProjectRequest(string? Name, int? RetentionDays);

internal sealed record AddMemberRequest(string? Login, string? Role);

internal sealed record RoleRequest(string? Role);

internal sealed record BudgetRequest(decimal? MonthlyUsd, decimal? DailyUsd, string? Policy, IReadOnlyList<ModelDowngrade>? Downgrades);

internal sealed record BudgetView(decimal? MonthlyUsd, decimal? DailyUsd, string Policy, IReadOnlyList<ModelDowngrade> Downgrades, DateTimeOffset UpdatedAt);

/// <summary>A period: what is spent, the limit, the state, the forecast's end, spend so far and the cone from now on.</summary>
internal sealed record PeriodView(
    DateTimeOffset Start,
    DateTimeOffset End,
    decimal SpentUsd,
    decimal? LimitUsd,
    string State,
    decimal LowUsd,
    decimal MidUsd,
    decimal HighUsd,
    IReadOnlyList<SpendPoint> Actual,
    IReadOnlyList<ConePoint> Cone);

internal sealed record BudgetStatusView(DateTimeOffset EvaluatedAt, string State, string? Period, PeriodView Day, PeriodView Month);

/// <summary>The budget, or <see langword="null"/> without one, and where spend stands either way.</summary>
internal sealed record BudgetResponse(BudgetView? Budget, BudgetStatusView Status);

/// <summary>Input rules shared by the management endpoints.</summary>
internal static class Input
{
    public const int MaxNameLength = 100;
    public const int MaxSlugLength = 64;
    private const int MaxLoginLength = 39;

    /// <summary>
    /// A display name: trimmed, 1–100 characters, without control or invisible
    /// formatting characters (such as bidirectional overrides that disguise text).
    /// </summary>
    public static bool TryName(string? value, out string name)
    {
        name = value?.Trim() ?? string.Empty;
        return name.Length is > 0 and <= MaxNameLength
            && !name.Any(c => char.IsControl(c) || CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.Format);
    }

    /// <summary>A URL-safe slug from a display name ("My App!" → "my-app"); "project" when nothing is left.</summary>
    public static string SlugFrom(string name)
    {
        var slug = new StringBuilder(MaxSlugLength);
        foreach (var c in name.ToLowerInvariant())
        {
            if (slug.Length == MaxSlugLength)
            {
                break;
            }

            if (c is (>= 'a' and <= 'z') or (>= '0' and <= '9'))
            {
                slug.Append(c);
            }
            else if (slug.Length > 0 && slug[^1] != '-')
            {
                slug.Append('-');
            }
        }

        var result = slug.ToString().Trim('-');
        return result.Length == 0 ? "project" : result;
    }

    public static bool TryLogin(string? value, out string login)
    {
        login = value?.Trim() ?? string.Empty;
        return login.Length is > 0 and <= MaxLoginLength && login.All(c => char.IsAsciiLetterOrDigit(c) || c == '-' || c == '_');
    }

    public static bool TryRole(string? value, out MembershipRole role)
    {
        switch (value)
        {
            case "owner":
                role = MembershipRole.Owner;
                return true;
            case "member":
                role = MembershipRole.Member;
                return true;
            default:
                role = default;
                return false;
        }
    }

    public static string RoleName(MembershipRole role) => role == MembershipRole.Owner ? "owner" : "member";
}

/// <summary>An alert rule to create or replace (decision 0028); <c>enabled</c> defaults to true, or stays as it was.</summary>
internal sealed record AlertRuleRequest(
    string? Name, string? Metric, string? Comparison, double? Threshold, int? WindowMinutes, string? WebhookUrl, bool? Enabled);

/// <summary>A rule and where it stands. <c>webhookUrl</c> is null for members: its path can hold a token.</summary>
internal sealed record AlertRuleView(
    Guid Id,
    string Name,
    string Metric,
    string Comparison,
    double Threshold,
    int WindowMinutes,
    string? WebhookUrl,
    string WebhookHost,
    bool Enabled,
    string State,
    DateTimeOffset StateSince,
    double? LastValue,
    DateTimeOffset? EvaluatedAt,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

internal sealed record AlertEventView(Guid Id, Guid RuleId, DateTimeOffset FiredAt, double FiredValue, DateTimeOffset? ResolvedAt, double? ResolvedValue);

internal sealed record AlertDeliveryView(
    Guid Id,
    Guid RuleId,
    Guid? EventId,
    string Kind,
    string Status,
    int Attempts,
    DateTimeOffset CreatedAt,
    DateTimeOffset? LastAttemptAt,
    DateTimeOffset? NextAttemptAt,
    int? LastStatusCode,
    string? LastError);

internal sealed record AlertsResponse(
    IReadOnlyList<AlertRuleView> Rules, IReadOnlyList<AlertEventView> Events, IReadOnlyList<AlertDeliveryView> Deliveries, int MaxRules);

/// <summary>A rule with its signing secret, shown only in this response.</summary>
internal sealed record AlertSecretResponse(AlertRuleView Rule, string Secret);

internal sealed record QueuedDelivery(Guid DeliveryId);

/// <summary>
/// An evaluator to create, replace or preview (decision 0044). <c>kind</c> is
/// <c>rule</c> or <c>judge</c>: left out, it is <c>rule</c> on a new evaluator
/// and stays as it was on a saved one. A rule has <c>rule</c> and <c>value</c>;
/// a judge has <c>criterion</c>, <c>judgeProvider</c> and <c>judgeModel</c>, and
/// may set <c>samplePercent</c> (10) and <c>dailyLimit</c> (200).
/// <c>enabled</c> defaults to true, or stays as it was. A preview needs no
/// name, and previews rules only.
/// </summary>
internal sealed record EvaluatorRequest(
    string? Name,
    string? Kind,
    string? Rule,
    string? Value,
    string? SpanName,
    string? Model,
    bool? Enabled,
    string? Criterion = null,
    string? JudgeProvider = null,
    string? JudgeModel = null,
    int? SamplePercent = null,
    int? DailyLimit = null);

/// <summary>An evaluator; a judge's last error is the reason it last stopped grading, cleared by its next verdict.</summary>
internal sealed record EvaluatorView(
    Guid Id,
    string Name,
    string Kind,
    string? Rule,
    string? Value,
    string? SpanName,
    string? Model,
    bool Enabled,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string? Criterion,
    string? JudgeProvider,
    string? JudgeModel,
    int? SamplePercent,
    int? DailyLimit,
    string? LastError,
    DateTimeOffset? LastErrorAt);

/// <summary>Passes and checks of one evaluator on one UTC day for one model.</summary>
internal sealed record EvalTallyView(Guid EvaluatorId, DateOnly Day, string? Model, long Passed, long Checked);

/// <summary>What one judge spent on one UTC day; <c>unpriced</c> counts the calls Pulse has no price for.</summary>
internal sealed record JudgeUsageView(Guid EvaluatorId, DateOnly Day, int Calls, long InputTokens, long OutputTokens, decimal CostUsd, int Unpriced);

internal sealed record EvaluatorsResponse(
    IReadOnlyList<EvaluatorView> Evaluators, IReadOnlyList<EvalTallyView> Tallies, IReadOnlyList<JudgeUsageView> Usage, int Days, int MaxEvaluators);

/// <summary>A recent call as a preview checked it; <c>passed</c> is null when it was stored without its reply.</summary>
internal sealed record EvalPreviewCall(string TraceId, string SpanId, string Name, string? Model, DateTimeOffset StartedAt, bool? Passed, string Reason);

internal sealed record EvalPreviewResponse(IReadOnlyList<EvalPreviewCall> Calls);

/// <summary>What a recent check stored: calls checked, how many passed, and calls skipped for want of a reply.</summary>
internal sealed record EvalCheckedResponse(int Checked, int Passed, int Skipped);

internal sealed record EvalResultView(
    string TraceId, string SpanId, string SpanName, string? Model, DateTimeOffset StartedAt, bool Passed, string Reason, DateTimeOffset EvaluatedAt);

internal sealed record EvalResultsResponse(IReadOnlyList<EvalResultView> Results);

/// <summary>
/// A stream entry Pulse accepted but could not store (decision 0041), without its
/// content. <c>receivedAt</c> is null when the entry cannot be read by this version.
/// </summary>
internal sealed record DeadLetterView(
    Guid Id,
    DateTimeOffset FailedAt,
    DateTimeOffset? ReceivedAt,
    DateTimeOffset ExpiresAt,
    string Error,
    int Failures,
    int Spans,
    int Traces,
    IReadOnlyList<string> SpanNames);

/// <summary>
/// One page of a project's dead letters, newest first. <c>notKept</c> counts those
/// that arrived after <c>limit</c> were kept, the last of them at <c>lastNotKeptAt</c>.
/// </summary>
internal sealed record DeadLettersResponse(
    IReadOnlyList<DeadLetterView> Items, string? Next, int Total, long NotKept, DateTimeOffset? LastNotKeptAt, int Limit);

/// <summary>How many dead letters went back to the ingest stream, and how many are left.</summary>
internal sealed record DeadLettersRetried(int Retried, int Remaining);
