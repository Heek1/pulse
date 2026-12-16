using System.Security.Cryptography;

namespace Pulse.Llm;

/// <summary>W3C trace-context identifiers: random, lowercase hex, never all zeros.</summary>
internal static class Ids
{
    /// <summary>A 16-byte trace id as 32 hex characters.</summary>
    public static string NewTraceId() => Random(16);

    /// <summary>An 8-byte span id as 16 hex characters.</summary>
    public static string NewSpanId() => Random(8);

    private static string Random(int length)
    {
        Span<byte> bytes = stackalloc byte[length];
        do
        {
            RandomNumberGenerator.Fill(bytes);
        }
        while (!bytes.ContainsAnyExcept((byte)0));

        return Convert.ToHexStringLower(bytes);
    }
}
