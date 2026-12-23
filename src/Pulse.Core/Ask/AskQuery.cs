using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Pulse.Core.Ask;

/// <summary>
/// An Ask Pulse question in its typed form (docs/decisions/0023 and 0029): every
/// field is a parameter of the traces API, so a query can only ask what the
/// parameterised query layer answers. The dashboard's <c>web/lib/ask/query.ts</c>
/// holds the same fields and checks.
/// </summary>
public sealed record AskQuery(
    string Window,
    string? Status,
    string? Provider,
    string? Model,
    string? User,
    string? Session,
    IReadOnlyList<string> Tags,
    string? Name,
    long? MinDurationMs,
    double? MinCostUsd,
    string? Feedback,
    string Sort,
    string Answer,
    int Limit);

/// <summary>A query that passed every check, or why it did not.</summary>
public sealed record AskValidation(AskQuery? Query, IReadOnlyList<string> Errors)
{
    public bool IsValid => Query is not null;
}

/// <summary>The allow-list of what an Ask Pulse query may say, and the limits of each field.</summary>
public static partial class AskRules
{
    public const string DefaultWindow = "24h";
    public const int DefaultLimit = 20;
    public const int MaxLimit = 100;
    public const int MaxTags = 10;
    public const int MaxQuestionLength = 300;
    public const double MaxCostUsd = 1_000_000;

    /// <summary>The traces API's longest window, 92 days, in milliseconds.</summary>
    public const long MaxWindowMs = 92L * 24 * 60 * 60 * 1000;

    public const long MaxDurationMs = MaxWindowMs;

    private const int MaxProvider = 64;
    private const int MaxModel = 128;
    private const int MaxText = 256;
    private const int MaxTag = 64;

    public static IReadOnlyList<string> Sorts { get; } = ["newest", "slowest", "costliest"];

    public static IReadOnlyList<string> Answers { get; } = ["list", "total"];

    public static IReadOnlyList<string> Statuses { get; } = ["ok", "error"];

    /// <summary>What people thought of an answer, as the traces API filters it (docs/decisions/0051).</summary>
    public static IReadOnlyList<string> FeedbackFilters { get; } = ["up", "down", "any", "comment"];

    public static IReadOnlyList<string> CalendarWindows { get; } = ["today", "yesterday", "this-week", "last-week"];

    /// <summary>The fields a query may have, in the order the dashboard lists them.</summary>
    public static IReadOnlyList<string> Fields { get; } =
        ["window", "status", "provider", "model", "user", "session", "tags", "name", "minDurationMs", "minCostUsd", "feedback", "sort", "answer", "limit"];

    public static AskQuery Default { get; } =
        new(DefaultWindow, null, null, null, null, null, [], null, null, null, null, "newest", "list", DefaultLimit);

    /// <summary>
    /// True for "90m", "24h" or "7d" back from now, up to 92 days, and for the
    /// calendar windows "today", "yesterday", "this-week" and "last-week".
    /// </summary>
    public static bool IsWindow(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (CalendarWindows.Contains(value, StringComparer.Ordinal))
        {
            return true;
        }

        var match = RelativeWindow().Match(value);
        if (!match.Success)
        {
            return false;
        }

        var amount = long.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        var unitMs = match.Groups[2].Value switch
        {
            "m" => 60_000L,
            "h" => 3_600_000L,
            _ => 86_400_000L,
        };
        return amount * unitMs <= MaxWindowMs;
    }

    /// <summary>
    /// Checks a query from outside Pulse's own code (a model's answer) against the
    /// allow-list: only known fields, each of the right type and within the API's
    /// limits. Missing fields take their defaults; anything else is an error.
    /// </summary>
    public static AskValidation Validate(JsonElement input)
    {
        if (input.ValueKind != JsonValueKind.Object)
        {
            return new AskValidation(null, ["A query is an object of fields."]);
        }

        var errors = new List<string>();
        var query = Default;
        foreach (var property in input.EnumerateObject())
        {
            if (property.Value.ValueKind == JsonValueKind.Null)
            {
                continue;
            }

            string? problem;
            switch (property.Name)
            {
                case "window":
                    problem = property.Value.ValueKind == JsonValueKind.String && IsWindow(property.Value.GetString()!)
                        ? null
                        : "must be a window such as 24h, 7d or yesterday";
                    query = problem is null ? query with { Window = property.Value.GetString()! } : query;
                    break;
                case "status":
                    (problem, var status) = OneOf(property.Value, Statuses);
                    query = query with { Status = status ?? query.Status };
                    break;
                case "provider":
                    (problem, var provider) = Provider(property.Value);
                    query = query with { Provider = provider ?? query.Provider };
                    break;
                case "model":
                    (problem, var model) = Text(property.Value, MaxModel);
                    query = query with { Model = model ?? query.Model };
                    break;
                case "user":
                    (problem, var user) = Text(property.Value, MaxText);
                    query = query with { User = user ?? query.User };
                    break;
                case "session":
                    (problem, var session) = Text(property.Value, MaxText);
                    query = query with { Session = session ?? query.Session };
                    break;
                case "name":
                    (problem, var name) = Text(property.Value, MaxText);
                    query = query with { Name = name ?? query.Name };
                    break;
                case "tags":
                    (problem, var tags) = Tags(property.Value);
                    query = query with { Tags = tags ?? query.Tags };
                    break;
                case "minDurationMs":
                    (problem, var duration) = WholeNumber(property.Value, 0, MaxDurationMs);
                    query = query with { MinDurationMs = duration ?? query.MinDurationMs };
                    break;
                case "minCostUsd":
                    (problem, var cost) = Dollars(property.Value);
                    query = query with { MinCostUsd = cost ?? query.MinCostUsd };
                    break;
                case "feedback":
                    (problem, var feedback) = OneOf(property.Value, FeedbackFilters);
                    query = query with { Feedback = feedback ?? query.Feedback };
                    break;
                case "sort":
                    (problem, var sort) = OneOf(property.Value, Sorts);
                    query = query with { Sort = sort ?? query.Sort };
                    break;
                case "answer":
                    (problem, var answer) = OneOf(property.Value, Answers);
                    query = query with { Answer = answer ?? query.Answer };
                    break;
                case "limit":
                    (problem, var limit) = WholeNumber(property.Value, 1, MaxLimit);
                    query = query with { Limit = limit is { } whole ? (int)whole : query.Limit };
                    break;
                default:
                    errors.Add($"\"{property.Name}\" is not a field Ask Pulse knows.");
                    continue;
            }

            if (problem is not null)
            {
                errors.Add($"\"{property.Name}\" {problem}.");
            }
        }

        return errors.Count > 0 ? new AskValidation(null, errors) : new AskValidation(query, []);
    }

    /// <summary>
    /// A question as typed: trimmed, 1 to <see cref="MaxQuestionLength"/>
    /// characters and free of control characters, or <see langword="null"/>.
    /// </summary>
    public static string? Question(string? question)
    {
        var trimmed = question?.Trim();
        return string.IsNullOrEmpty(trimmed) || trimmed.Length > MaxQuestionLength || HasControl(trimmed) ? null : trimmed;
    }

    private static bool HasControl(string text) => text.Any(c => c < ' ' || c == '\u007f');

    private static (string? Problem, string? Value) Text(JsonElement value, int max)
    {
        if (value.ValueKind != JsonValueKind.String)
        {
            return ("must be text", null);
        }

        var trimmed = value.GetString()!.Trim();
        return trimmed.Length == 0 || trimmed.Length > max || HasControl(trimmed)
            ? ($"must be 1 to {max.ToString(CultureInfo.InvariantCulture)} characters, without control characters", null)
            : (null, trimmed);
    }

    private static (string? Problem, string? Value) OneOf(JsonElement value, IReadOnlyList<string> allowed) =>
        value.ValueKind == JsonValueKind.String && allowed.Contains(value.GetString()!, StringComparer.Ordinal)
            ? (null, value.GetString())
            : ($"must be one of {string.Join(", ", allowed)}", null);

    private static (string? Problem, string? Value) Provider(JsonElement value)
    {
        var (problem, text) = Text(value, MaxProvider);
        if (problem is not null)
        {
            return (problem, null);
        }

#pragma warning disable CA1308 // Provider ids are lower case, as the ingest API and the dashboard keep them.
        var provider = text!.ToLowerInvariant();
#pragma warning restore CA1308
        return ProviderId().IsMatch(provider) ? (null, provider) : ("must be a provider id such as openai", null);
    }

    private static (string? Problem, double? Value) Dollars(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var cost) && double.IsFinite(cost) && cost is >= 0 and <= MaxCostUsd
            ? (null, cost)
            : ($"must be a number of US dollars from 0 to {MaxCostUsd.ToString(CultureInfo.InvariantCulture)}", null);

    private static (string? Problem, long? Value) WholeNumber(JsonElement value, long min, long max)
    {
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) && double.IsFinite(number)
            && Math.Floor(number) == number && number >= min && number <= max)
        {
            return (null, (long)number);
        }

        return ($"must be a whole number from {min.ToString(CultureInfo.InvariantCulture)} to {max.ToString(CultureInfo.InvariantCulture)}", null);
    }

    private static (string? Problem, IReadOnlyList<string>? Value) Tags(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > MaxTags)
        {
            return ($"must be a list of at most {MaxTags.ToString(CultureInfo.InvariantCulture)} tags", null);
        }

        var tags = new List<string>();
        foreach (var item in value.EnumerateArray())
        {
            var (problem, tag) = Text(item, MaxTag);
            if (problem is not null)
            {
                return (problem, null);
            }

            if (!tags.Contains(tag!, StringComparer.Ordinal))
            {
                tags.Add(tag!);
            }
        }

        return (null, tags);
    }

    [GeneratedRegex("^([1-9][0-9]{0,5})([mhd])$", RegexOptions.CultureInvariant)]
    private static partial Regex RelativeWindow();

    [GeneratedRegex("^[a-z0-9][a-z0-9_.-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex ProviderId();
}
