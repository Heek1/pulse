using System.Text.Json;
using System.Text.RegularExpressions;

namespace Pulse.Core.Ingest;

/// <summary>
/// Reads what the SDK's Privacy Shield masked in a span: one attribute per kind,
/// <c>pulse.privacy.&lt;kind&gt;</c>, holding how many values of that kind it replaced
/// (docs/decisions/0014). Only counts arrive; the values never leave the app.
/// Anything that does not look like such a count is ignored rather than rejected,
/// because the attributes belong to the span and were already accepted with it.
/// </summary>
public static partial class PrivacyCounts
{
    /// <summary>The attribute prefix the SDK writes counts under.</summary>
    public const string Prefix = "pulse.privacy.";

    /// <summary>Kinds counted per span; the rest are dropped, in name order.</summary>
    public const int MaxKindsPerSpan = 16;

    /// <summary>The largest count taken from one span.</summary>
    public const int MaxCount = 1_000_000;

    private static readonly IReadOnlyDictionary<string, int> Empty = new Dictionary<string, int>();

    /// <summary>The counts in <paramref name="attributes"/>, by kind; empty when there are none.</summary>
    public static IReadOnlyDictionary<string, int> Read(JsonElement attributes)
    {
        if (attributes.ValueKind != JsonValueKind.Object)
        {
            return Empty;
        }

        var counts = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (var property in attributes.EnumerateObject())
        {
            if (!property.Name.StartsWith(Prefix, StringComparison.Ordinal))
            {
                continue;
            }

            var kind = property.Name[Prefix.Length..];
            if (KindPattern().IsMatch(kind)
                && property.Value.ValueKind == JsonValueKind.Number
                && property.Value.TryGetInt32(out var count)
                && count is > 0 and <= MaxCount)
            {
                counts[kind] = count; // a repeated key keeps its last value, as JSON readers do
            }
        }

        return counts.Count == 0
            ? Empty
            : counts.Take(MaxKindsPerSpan).ToDictionary(c => c.Key, c => c.Value, StringComparer.Ordinal);
    }

    /// <summary>The counts in a JSON object's text; empty for null or anything but an object.</summary>
    public static IReadOnlyDictionary<string, int> Read(string? json)
    {
        if (string.IsNullOrEmpty(json))
        {
            return Empty;
        }

        using var document = JsonDocument.Parse(json);
        return Read(document.RootElement);
    }

    /// <summary>A kind as the SDK names it: built-in (<c>email</c>, <c>card</c>, …) or a custom pattern's name.</summary>
    [GeneratedRegex("^[a-z][a-z0-9_]{0,31}$", RegexOptions.CultureInvariant)]
    private static partial Regex KindPattern();
}
