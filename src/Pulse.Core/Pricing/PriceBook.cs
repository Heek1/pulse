using System.Text.RegularExpressions;

namespace Pulse.Core.Pricing;

/// <summary>
/// A model's list price from <see cref="ValidFrom"/> on, in USD per million tokens.
/// The cache prices are optional (docs/decisions/0042): a missing read or write
/// price is the input price, a missing long-write price the write price.
/// </summary>
public sealed record ModelPricePoint(
    string Provider,
    string Model,
    DateTimeOffset ValidFrom,
    decimal InputPerMTok,
    decimal OutputPerMTok,
    decimal? CacheReadPerMTok = null,
    decimal? CacheWritePerMTok = null,
    decimal? CacheWriteLongPerMTok = null)
{
    /// <summary>What these token counts cost at this price, in USD rounded to 8 decimal places.</summary>
    public decimal CostOf(long inputTokens, long outputTokens) =>
        Round(((inputTokens * InputPerMTok) + (outputTokens * OutputPerMTok)) / 1_000_000m);

    /// <summary>
    /// What a call cost with part of its input served or stored by the prompt
    /// cache, and what the cache saved against paying the input price for every
    /// input token (negative when it wrote more than it read).
    /// </summary>
    public CallCost CostOf(long inputTokens, long outputTokens, CacheUsage cache)
    {
        var input = Math.Max(inputTokens, 0);
        var read = Math.Clamp(cache.Read, 0, input);
        var written = Math.Clamp(cache.Written, 0, input - read);
        var writtenLong = Math.Clamp(cache.WrittenLong, 0, written);

        var writePrice = CacheWritePerMTok ?? InputPerMTok;
        var inputCost = ((input - read - written) * InputPerMTok)
            + (read * (CacheReadPerMTok ?? InputPerMTok))
            + ((written - writtenLong) * writePrice)
            + (writtenLong * (CacheWriteLongPerMTok ?? writePrice));

        return new CallCost(
            Round((inputCost + (outputTokens * OutputPerMTok)) / 1_000_000m),
            Round(((input * InputPerMTok) - inputCost) / 1_000_000m));
    }

    private static decimal Round(decimal usd) => Math.Round(usd, 8, MidpointRounding.AwayFromZero);
}

/// <summary>A call's cost and what the prompt cache saved on it, in USD rounded to 8 decimal places.</summary>
public readonly record struct CallCost(decimal Cost, decimal CacheSaved);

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
    /// Cost of a call whose input was partly read from or written to the prompt
    /// cache, and what the cache saved; <c>null</c> when the model is unknown or
    /// no token counts were reported.
    /// </summary>
    public CallCost? Price(string? provider, string? model, int? inputTokens, int? outputTokens, CacheUsage cache, DateTimeOffset at)
    {
        if (inputTokens is null && outputTokens is null)
        {
            return null;
        }

        return Find(provider, model, at)?.CostOf(inputTokens ?? 0, outputTokens ?? 0, cache);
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
