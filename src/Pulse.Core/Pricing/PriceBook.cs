using System.Text.RegularExpressions;

namespace Pulse.Core.Pricing;

/// <summary>A model's list price from <see cref="ValidFrom"/> on.</summary>
public sealed record ModelPricePoint(string Provider, string Model, DateTimeOffset ValidFrom, decimal InputPerMTok, decimal OutputPerMTok)
{
    /// <summary>What these token counts cost at this price, in USD rounded to 8 decimal places.</summary>
    public decimal CostOf(long inputTokens, long outputTokens) =>
        Math.Round(((inputTokens * InputPerMTok) + (outputTokens * OutputPerMTok)) / 1_000_000m, 8, MidpointRounding.AwayFromZero);
}

/// <summary>
/// Answers "what did this call cost?" from the price table. The price in force
/// when the span <em>started</em> is used, so later price changes never rewrite
/// history. Provider APIs report dated or prefixed model ids
/// (<c>gpt-4.1-2025-04-14</c>, <c>claude-sonnet-4-5-20250929</c>,
/// <c>models/gemini-2.5-pro</c>); when there is no exact entry, the base id is tried.
/// </summary>
public sealed partial class PriceBook
{
    private readonly Dictionary<(string Provider, string Model), ModelPricePoint[]> _prices;

    public PriceBook(IEnumerable<ModelPricePoint> prices)
    {
        ArgumentNullException.ThrowIfNull(prices);
        _prices = prices
            .GroupBy(p => (Normalize(p.Provider), Normalize(p.Model)))
            .ToDictionary(g => g.Key, g => g.OrderBy(p => p.ValidFrom).ToArray());
    }

    /// <summary>An empty book: every call is unpriced.</summary>
    public static PriceBook Empty { get; } = new([]);

    /// <summary>Number of distinct models with a price.</summary>
    public int ModelCount => _prices.Count;

    /// <summary>The price in force for <paramref name="model"/> at <paramref name="at"/>, if any.</summary>
    public ModelPricePoint? Find(string? provider, string? model, DateTimeOffset at)
    {
        if (string.IsNullOrWhiteSpace(provider) || string.IsNullOrWhiteSpace(model))
        {
            return null;
        }

        var normalizedProvider = Normalize(provider);
        foreach (var candidate in Candidates(Normalize(model)))
        {
            if (_prices.TryGetValue((normalizedProvider, candidate), out var history))
            {
                // Latest price whose validity started at or before the call.
                for (var i = history.Length - 1; i >= 0; i--)
                {
                    if (history[i].ValidFrom <= at)
                    {
                        return history[i];
                    }
                }

                return null;
            }
        }

        return null;
    }

    /// <summary>
    /// Cost in USD, rounded to 8 decimal places; <c>null</c> when the model is
    /// unknown or no token counts were reported.
    /// </summary>
    public decimal? Cost(string? provider, string? model, int? inputTokens, int? outputTokens, DateTimeOffset at)
    {
        if (inputTokens is null && outputTokens is null)
        {
            return null;
        }

        var price = Find(provider, model, at);
        if (price is null)
        {
            return null;
        }

        return price.CostOf(inputTokens ?? 0, outputTokens ?? 0);
    }

    /// <summary>
    /// Every model with a price in force at <paramref name="at"/>, with that price,
    /// ordered by provider and model.
    /// </summary>
    public IReadOnlyList<ModelPricePoint> Current(DateTimeOffset at) =>
    [
        .. _prices.Values
            .Select(history => history.LastOrDefault(p => p.ValidFrom <= at))
            .OfType<ModelPricePoint>()
            .OrderBy(p => p.Provider, StringComparer.Ordinal)
            .ThenBy(p => p.Model, StringComparer.Ordinal),
    ];

    private static IEnumerable<string> Candidates(string model)
    {
        yield return model;

        var withoutPrefix = model.StartsWith("models/", StringComparison.Ordinal) ? model["models/".Length..] : model;
        if (!string.Equals(withoutPrefix, model, StringComparison.Ordinal))
        {
            yield return withoutPrefix;
        }

        var undated = DateSuffix().Replace(withoutPrefix, string.Empty);
        if (!string.Equals(undated, withoutPrefix, StringComparison.Ordinal))
        {
            yield return undated;
        }
    }

    private static string Normalize(string value) => value.Trim().ToLowerInvariant();

    // -2025-04-14, -20250929 or @20250929 at the end of a model id.
    [GeneratedRegex(@"(?:-\d{4}-\d{2}-\d{2}|[-@]\d{8})$", RegexOptions.CultureInvariant)]
    private static partial Regex DateSuffix();
}
