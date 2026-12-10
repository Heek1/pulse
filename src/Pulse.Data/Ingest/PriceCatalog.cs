using Npgsql;
using Pulse.Core.Pricing;

namespace Pulse.Data.Ingest;

/// <summary>
/// The price table as a <see cref="PriceBook"/>, reloaded every
/// <see cref="RefreshInterval"/>. The table is small (one row per model and
/// price change), so the whole of it is held in memory.
/// </summary>
public sealed class PriceCatalog(NpgsqlDataSource dataSource, TimeProvider time)
{
    public static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(5);

    private volatile Snapshot _snapshot = new(PriceBook.Empty, DateTimeOffset.MinValue);

    public async ValueTask<PriceBook> GetAsync(CancellationToken cancellationToken)
    {
        var snapshot = _snapshot;
        if (time.GetUtcNow() - snapshot.LoadedAt < RefreshInterval)
        {
            return snapshot.Book;
        }

        var prices = new List<ModelPricePoint>();
        await using (var command = dataSource.CreateCommand(
            """
            SELECT provider, model, valid_from, input_per_mtok, output_per_mtok,
                   cache_read_per_mtok, cache_write_per_mtok, cache_write_long_per_mtok
            FROM model_prices
            """))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                prices.Add(new ModelPricePoint(
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.GetFieldValue<DateTimeOffset>(2),
                    reader.GetDecimal(3),
                    reader.GetDecimal(4),
                    reader.IsDBNull(5) ? null : reader.GetDecimal(5),
                    reader.IsDBNull(6) ? null : reader.GetDecimal(6),
                    reader.IsDBNull(7) ? null : reader.GetDecimal(7)));
            }
        }

        var book = new PriceBook(prices);
        _snapshot = new Snapshot(book, time.GetUtcNow());
        return book;
    }

    private sealed record Snapshot(PriceBook Book, DateTimeOffset LoadedAt);
}
