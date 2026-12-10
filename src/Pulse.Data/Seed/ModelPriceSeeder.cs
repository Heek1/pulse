using System.Text.Json;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;

namespace Pulse.Data.Seed;

/// <summary>
/// Loads the bundled list prices (<c>Seed/model-prices.json</c>) into
/// <c>model_prices</c>. Existing rows are never changed: a new price is a new
/// row with a later <c>valid_from</c>, added to the JSON file by pull request.
/// </summary>
public sealed partial class ModelPriceSeeder(NpgsqlDataSource dataSource, ILogger<ModelPriceSeeder> logger)
{
    private const string ResourceName = "Pulse.Data.Seed.model-prices.json";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
    };

    /// <summary>Inserts prices that are not stored yet; returns how many were added.</summary>
    public async Task<int> SeedAsync(CancellationToken cancellationToken)
    {
        var prices = Load();

        await using var command = dataSource.CreateCommand(
            """
            INSERT INTO model_prices (provider, model, valid_from, input_per_mtok, output_per_mtok,
                                      cache_read_per_mtok, cache_write_per_mtok, cache_write_long_per_mtok)
            SELECT * FROM unnest(@providers, @models, @valid_from, @input, @output, @cache_read, @cache_write, @cache_write_long)
            ON CONFLICT DO NOTHING
            """);
        command.Parameters.Add(new NpgsqlParameter<string[]>("providers", [.. prices.Select(p => p.Provider)]));
        command.Parameters.Add(new NpgsqlParameter<string[]>("models", [.. prices.Select(p => p.Model)]));
        command.Parameters.Add(new NpgsqlParameter<DateTime[]>("valid_from", [.. prices.Select(p => p.ValidFrom.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc))])
        {
            NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.TimestampTz,
        });
        command.Parameters.Add(new NpgsqlParameter<decimal[]>("input", [.. prices.Select(p => p.InputPerMTok)]));
        command.Parameters.Add(new NpgsqlParameter<decimal[]>("output", [.. prices.Select(p => p.OutputPerMTok)]));
        command.Parameters.Add(new NpgsqlParameter<decimal?[]>("cache_read", [.. prices.Select(p => p.CacheReadPerMTok)]));
        command.Parameters.Add(new NpgsqlParameter<decimal?[]>("cache_write", [.. prices.Select(p => p.CacheWritePerMTok)]));
        command.Parameters.Add(new NpgsqlParameter<decimal?[]>("cache_write_long", [.. prices.Select(p => p.CacheWriteLongPerMTok)]));

        var inserted = await command.ExecuteNonQueryAsync(cancellationToken);
        LogSeeded(logger, inserted, prices.Count);
        return inserted;
    }

    /// <summary>Reads and validates the bundled price list.</summary>
    internal static IReadOnlyList<PriceSeed> Load()
    {
        using var stream = typeof(ModelPriceSeeder).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"Embedded resource '{ResourceName}' is missing.");
        var file = JsonSerializer.Deserialize<PriceSeedFile>(stream, JsonOptions)
            ?? throw new InvalidOperationException("The model price list is empty.");

        foreach (var price in file.Prices)
        {
            if (string.IsNullOrWhiteSpace(price.Provider) || string.IsNullOrWhiteSpace(price.Model)
                || price.InputPerMTok < 0 || price.OutputPerMTok < 0
                || price.CacheReadPerMTok < 0 || price.CacheWritePerMTok < 0 || price.CacheWriteLongPerMTok < 0
                || !string.Equals(price.Provider, price.Provider.ToLowerInvariant(), StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"Invalid price entry for '{price.Provider}/{price.Model}'.");
            }
        }

        var duplicate = file.Prices
            .GroupBy(p => (p.Provider, p.Model, p.ValidFrom))
            .FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null)
        {
            throw new InvalidOperationException($"Duplicate price entry for '{duplicate.Key.Provider}/{duplicate.Key.Model}'.");
        }

        return file.Prices;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Model prices seeded: {Inserted} new of {Total} bundled")]
    private static partial void LogSeeded(ILogger logger, int inserted, int total);

    internal sealed record PriceSeedFile(string AsOf, string Note, IReadOnlyList<PriceSeed> Prices);

    internal sealed record PriceSeed(
        string Provider,
        string Model,
        DateOnly ValidFrom,
        decimal InputPerMTok,
        decimal OutputPerMTok,
        decimal? CacheReadPerMTok = null,
        decimal? CacheWritePerMTok = null,
        decimal? CacheWriteLongPerMTok = null);
}
