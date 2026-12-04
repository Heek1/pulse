using System.Buffers;
using System.Buffers.Binary;
using System.Buffers.Text;

namespace Pulse.Core.Query;

/// <summary>
/// Position in a trace list ordered by <c>(started_at, trace_id)</c> descending:
/// the last row of the previous page. Opaque to clients (24 bytes, base64url).
/// A cursor only moves a position; the project and filters always come from the
/// request, so a forged cursor reveals nothing.
/// </summary>
public readonly record struct TraceCursor(DateTimeOffset StartedAt, Guid TraceId)
{
    private const int Size = 24;
    private const int EncodedLength = 32;

    public string Encode()
    {
        Span<byte> bytes = stackalloc byte[Size];
        BinaryPrimitives.WriteInt64BigEndian(bytes, (StartedAt.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) / TimeSpan.TicksPerMicrosecond);
        TraceId.TryWriteBytes(bytes[8..], bigEndian: true, out _);
        return Base64Url.EncodeToString(bytes);
    }

    public static bool TryDecode(string? value, out TraceCursor cursor)
    {
        cursor = default;
        Span<byte> bytes = stackalloc byte[Size + 3];
        // The OperationStatus overload reports bad input instead of throwing (TryDecodeFromChars throws).
        if (value is not { Length: EncodedLength }
            || Base64Url.DecodeFromChars(value, bytes, out var consumed, out var written) != OperationStatus.Done
            || consumed != EncodedLength
            || written != Size)
        {
            return false;
        }

        var microseconds = BinaryPrimitives.ReadInt64BigEndian(bytes);
        const long MaxMicroseconds = 253_402_300_799L * 1_000_000L; // 9999-12-31T23:59:59Z
        if (microseconds is < 0 or > MaxMicroseconds)
        {
            return false;
        }

        cursor = new TraceCursor(
            DateTimeOffset.UnixEpoch.AddTicks(microseconds * TimeSpan.TicksPerMicrosecond),
            new Guid(bytes[8..Size], bigEndian: true));
        return true;
    }
}
