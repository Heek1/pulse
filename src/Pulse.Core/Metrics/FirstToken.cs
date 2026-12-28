using System.Text.Json;

namespace Pulse.Core.Metrics;

/// <summary>
/// How long a streamed model call took to send its first token: the wait a
/// person sees before the answer starts to appear (docs/decisions/0054). It
/// travels as a span attribute, under Pulse's own name or an OpenTelemetry one.
/// </summary>
public static class FirstToken
{
    /// <summary>What Pulse's SDKs record, in milliseconds.</summary>
    public const string Attribute = "pulse.time_to_first_token_ms";

    /// <summary>The names it is read from, in order, and what turns each into milliseconds.</summary>
    private static readonly (string Name, double Scale)[] Sources =
    [
        (Attribute, 1),
        ("gen_ai.response.time_to_first_chunk", 1000), // OpenTelemetry GenAI semantic conventions
        ("gen_ai.client.operation.time_to_first_chunk", 1000), // the Vercel AI SDK
        ("ai.response.msToFirstChunk", 1), // the Vercel AI SDK before version 7
    ];

    /// <summary>Rounding may put the first token of a one-chunk answer this far past the call's end.</summary>
    private const double ToleranceMs = 1;

    /// <summary>
    /// The time to the first token in milliseconds, or <c>null</c> when the call
    /// did not stream or the value cannot be right: negative, or longer than the call.
    /// </summary>
    public static double? From(JsonElement? attributes, double durationMs)
    {
        if (attributes is not { ValueKind: JsonValueKind.Object } values)
        {
            return null;
        }

        foreach (var (name, scale) in Sources)
        {
            if (values.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number))
            {
                var milliseconds = number * scale;
                return milliseconds >= 0 && milliseconds <= durationMs + ToleranceMs ? Math.Min(milliseconds, durationMs) : null;
            }
        }

        return null;
    }
}
