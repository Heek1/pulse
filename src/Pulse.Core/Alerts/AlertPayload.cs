using System.Globalization;
using System.Text.Json;

namespace Pulse.Core.Alerts;

/// <summary>Why a webhook is sent.</summary>
public enum AlertDeliveryKind
{
    Firing,
    Resolved,
    Test,
}

/// <summary>The project a webhook is about.</summary>
public sealed record AlertPayloadProject(Guid Id, string Name);

/// <summary>The rule a webhook is about, as it was when the event happened.</summary>
public sealed record AlertPayloadRule(Guid Id, string Name, string Metric, string Comparison, double Threshold, int WindowMinutes);

/// <summary>
/// A webhook's body (docs/decisions/0028). It is written once, when the
/// delivery is queued, and every attempt sends the same bytes. <c>text</c> is
/// a sentence a chat tool can show as it is.
/// </summary>
public sealed record AlertPayload(
    string Type,
    Guid DeliveryId,
    DateTimeOffset CreatedAt,
    string Text,
    AlertPayloadProject Project,
    AlertPayloadRule Rule,
    double? Value,
    DateTimeOffset? FiredAt,
    DateTimeOffset? ResolvedAt);

public static class AlertPayloads
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>The event's name, in the body's <c>type</c> and the <c>Pulse-Event</c> header.</summary>
    public static string EventName(AlertDeliveryKind kind) => kind switch
    {
        AlertDeliveryKind.Firing => "alert.firing",
        AlertDeliveryKind.Resolved => "alert.resolved",
        AlertDeliveryKind.Test => "alert.test",
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    public static string Name(AlertDeliveryKind kind) => kind switch
    {
        AlertDeliveryKind.Firing => "firing",
        AlertDeliveryKind.Resolved => "resolved",
        AlertDeliveryKind.Test => "test",
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    public static bool TryParseKind(string? value, out AlertDeliveryKind kind)
    {
        (var known, kind) = value switch
        {
            "firing" => (true, AlertDeliveryKind.Firing),
            "resolved" => (true, AlertDeliveryKind.Resolved),
            "test" => (true, AlertDeliveryKind.Test),
            _ => (false, AlertDeliveryKind.Test),
        };
        return known;
    }

    public static AlertPayload Create(
        AlertDeliveryKind kind,
        Guid deliveryId,
        DateTimeOffset createdAt,
        AlertPayloadProject project,
        AlertPayloadRule rule,
        double? value,
        DateTimeOffset? firedAt,
        DateTimeOffset? resolvedAt)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(rule);
        return new AlertPayload(EventName(kind), deliveryId, createdAt, Sentence(kind, project, rule, value), project, rule, value, firedAt, resolvedAt);
    }

    public static byte[] Serialize(AlertPayload payload) => JsonSerializer.SerializeToUtf8Bytes(payload, Json);

    /// <summary>"Checkout errors is firing in Shop: error rate above 3% over the last 10 minutes, now 4.2%."</summary>
    public static string Sentence(AlertDeliveryKind kind, AlertPayloadProject project, AlertPayloadRule rule, double? value)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(rule);
        var condition = Condition(rule);
        // Without a value (too little data, or the rule was turned off or changed) the sentence ends at the condition.
        var now = value is { } v ? $", now {Format(rule.Metric, v)}" : string.Empty;
        var sentence = kind switch
        {
            AlertDeliveryKind.Firing => $"{rule.Name} is firing in {project.Name}: {condition}{now}.",
            AlertDeliveryKind.Resolved => $"{rule.Name} resolved in {project.Name}: {condition} no longer holds{now}.",
            _ => $"Test from Pulse for {rule.Name} in {project.Name}: {condition}.",
        };
        return sentence;
    }

    /// <summary>"error rate above 3% over 10 minutes"</summary>
    public static string Condition(AlertPayloadRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        var metric = rule.Metric switch
        {
            "error_rate" => "error rate",
            "cost" => "cost",
            "p95_latency" => "p95 latency",
            "calls" => "calls",
            _ => rule.Metric,
        };
        var window = rule.WindowMinutes switch
        {
            1 => "the last minute",
            60 => "the last hour",
            1440 => "the last day",
            var m when m % 60 == 0 => string.Create(CultureInfo.InvariantCulture, $"the last {m / 60} hours"),
            var m => string.Create(CultureInfo.InvariantCulture, $"the last {m} minutes"),
        };
        return $"{metric} {rule.Comparison} {Format(rule.Metric, rule.Threshold)} over {window}";
    }

    /// <summary>A value in its metric's unit: 4.2%, $5.00, 1,250 ms, 42 calls.</summary>
    public static string Format(string metric, double value) => metric switch
    {
        "error_rate" => string.Create(CultureInfo.InvariantCulture, $"{value:0.##}%"),
        "cost" => string.Create(CultureInfo.InvariantCulture, $"${value:#,0.00##}"),
        "p95_latency" => string.Create(CultureInfo.InvariantCulture, $"{value:#,0} ms"),
        "calls" => string.Create(CultureInfo.InvariantCulture, $"{value:#,0} {(value == 1 ? "call" : "calls")}"),
        _ => value.ToString(CultureInfo.InvariantCulture),
    };
}
