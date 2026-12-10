using System.Text.Json;
using Pulse.Core.Ingest;

namespace Pulse.Core.Pricing;

/// <summary>
/// The input tokens that the provider's prompt cache served or stored, for one
/// call or summed over many (docs/decisions/0042). Each count is a part of the
/// input tokens: <see cref="Written"/> includes <see cref="WrittenLong"/>.
/// </summary>
/// <param name="Read">Input tokens read from the cache.</param>
/// <param name="Written">Input tokens written to the cache, at any lifetime.</param>
/// <param name="WrittenLong">Of those written, the ones with the provider's longer lifetime.</param>
public readonly record struct CacheUsage(long Read, long Written, long WrittenLong)
{
    /// <summary>Input tokens read from the cache (OpenTelemetry GenAI semantic conventions).</summary>
    public const string ReadAttribute = "gen_ai.usage.cache_read.input_tokens";

    /// <summary>Input tokens written to the cache (OpenTelemetry GenAI semantic conventions).</summary>
    public const string WriteAttribute = "gen_ai.usage.cache_creation.input_tokens";

    /// <summary>Of the written tokens, those with the longer lifetime (Anthropic 1 hour, OpenAI 12 hours).</summary>
    public const string LongWriteAttribute = "pulse.usage.cache_creation.long_input_tokens";

    // The same counts under the names the Anthropic SDK's own instrumentation uses.
    private const string WriteAlias = "gen_ai.usage.cache_write.input_tokens";
    private const string LongWriteAlias = "anthropic.usage.cache_creation.ephemeral_1h_input_tokens";

    /// <summary>True when the call neither read from nor wrote to the cache.</summary>
    public bool IsEmpty => Read == 0 && Written == 0;

    /// <summary>
    /// Reads the counts from a span's attributes. A count that is not a whole
    /// number in range is ignored; reads are capped at the input tokens, writes at
    /// what is left of them, and long writes at the writes.
    /// </summary>
    public static CacheUsage From(JsonElement? attributes, int? inputTokens)
    {
        if (inputTokens is not > 0 || attributes is not { ValueKind: JsonValueKind.Object } values)
        {
            return default;
        }

        var read = Math.Min(Count(values, ReadAttribute) ?? 0, inputTokens.Value);
        var written = Math.Min(Count(values, WriteAttribute) ?? Count(values, WriteAlias) ?? 0, inputTokens.Value - read);
        var writtenLong = Math.Min(Count(values, LongWriteAttribute) ?? Count(values, LongWriteAlias) ?? 0, written);
        return new CacheUsage(read, written, writtenLong);
    }

    private static long? Count(JsonElement attributes, string name) =>
        attributes.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.Number
        && value.TryGetInt64(out var count)
        && count is >= 0 and <= IngestLimits.MaxTokens
            ? count
            : null;
}
