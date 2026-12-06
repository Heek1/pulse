namespace Pulse.Core.Budgets;

/// <summary>
/// What Budget Guard did to one model call, as the SDK recorded it on the
/// call's span in <c>pulse.guard.*</c> attributes (docs/decisions/0026). The
/// trace view marks these calls. Attributes are whatever an app sent, so only
/// the SDK's own values are kept.
/// </summary>
/// <param name="Action"><c>warn</c>, <c>downgrade</c> or <c>block</c>.</param>
/// <param name="Reason"><c>exceeded</c>, or <c>unreachable</c> when Pulse could not be reached and the app fails closed.</param>
/// <param name="Period"><c>day</c> or <c>month</c>: the budget that was used up.</param>
/// <param name="RequestedModel">For a downgrade, the model the app asked for; the span's model is the one called.</param>
public sealed record SpanGuard(string Action, string? Reason, string? Period, string? RequestedModel)
{
    public const string ActionAttribute = "pulse.guard.action";
    public const string ReasonAttribute = "pulse.guard.reason";
    public const string PeriodAttribute = "pulse.guard.period";
    public const string RequestedModelAttribute = "pulse.guard.requested_model";

    /// <summary>The guard's mark on a span from its attribute values, or <see langword="null"/> when it has none.</summary>
    public static SpanGuard? Read(string? action, string? reason, string? period, string? requestedModel)
    {
        if (action is not ("warn" or "downgrade" or "block"))
        {
            return null;
        }

        return new SpanGuard(
            action,
            reason is "exceeded" or "unreachable" ? reason : null,
            period is "day" or "month" ? period : null,
            action == "downgrade" && BudgetRules.IsModel(requestedModel) ? requestedModel : null);
    }
}
