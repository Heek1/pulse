using System.Globalization;

namespace Pulse.Core.Ingest;

/// <summary>
/// W3C trace-context identifiers. A trace id is 16 bytes (32 hex characters),
/// stored as a <c>uuid</c>; a span id is 8 bytes (16 hex characters), stored as a
/// <c>bigint</c>. All-zero ids are invalid, as in the W3C specification.
/// </summary>
public static class TraceIds
{
    /// <summary>Parses a 32-character hex trace id (either case).</summary>
    public static bool TryParseTraceId(string? hex, out Guid traceId)
    {
        traceId = default;
        return hex is { Length: 32 }
            && IsHex(hex)
            && Guid.TryParseExact(hex, "N", out traceId)
            && traceId != Guid.Empty;
    }

    /// <summary>Parses a 16-character hex span id (either case).</summary>
    public static bool TryParseSpanId(string? hex, out long spanId)
    {
        spanId = default;
        if (hex is null || hex.Length != 16 || !IsHex(hex)
            || !ulong.TryParse(hex, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var value)
            || value == 0)
        {
            return false;
        }

        spanId = unchecked((long)value);
        return true;
    }

    /// <summary>Lowercase hex form of a trace id, as the API returns it.</summary>
    public static string FormatTraceId(Guid traceId) => traceId.ToString("N");

    /// <summary>Lowercase hex form of a span id, as the API returns it.</summary>
    public static string FormatSpanId(long spanId) =>
        unchecked((ulong)spanId).ToString("x16", CultureInfo.InvariantCulture);

    private static bool IsHex(string value)
    {
        foreach (var c in value)
        {
            if (!char.IsAsciiHexDigit(c))
            {
                return false;
            }
        }

        return true;
    }
}
