using System.Buffers;
using System.Buffers.Binary;
using System.Buffers.Text;
using System.Text;
using Pulse.Core.Ingest;

namespace Pulse.Core.Query;

/// <summary>
/// Position in a session list ordered by <c>(last activity, session_ref)</c>
/// descending: the last row of the previous page. Opaque to clients (8 bytes of
/// time and the ref in UTF-8, base64url). Like <see cref="TraceCursor"/> it only
/// moves a position, so a forged one reveals nothing.
/// </summary>
public readonly record struct SessionCursor(DateTimeOffset EndedAt, string SessionRef)
{
    private const int TimeSize = 8;
    private const int MaxSize = TimeSize + (IngestLimits.MaxRefLength * 3); // a UTF-16 unit is at most 3 bytes of UTF-8
    private const long MaxMicroseconds = 253_402_300_799L * 1_000_000L; // 9999-12-31T23:59:59Z

    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public string Encode()
    {
        var bytes = new byte[TimeSize + Encoding.UTF8.GetByteCount(SessionRef)];
        BinaryPrimitives.WriteInt64BigEndian(bytes, (EndedAt.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) / TimeSpan.TicksPerMicrosecond);
        Encoding.UTF8.GetBytes(SessionRef, bytes.AsSpan(TimeSize));
        return Base64Url.EncodeToString(bytes);
    }

    public static bool TryDecode(string? value, out SessionCursor cursor)
    {
        cursor = default;
        if (value is null || value.Length > Base64Url.GetEncodedLength(MaxSize))
        {
            return false;
        }

        var bytes = new byte[Base64Url.GetMaxDecodedLength(value.Length)];
        // The OperationStatus overload reports bad input instead of throwing.
        if (Base64Url.DecodeFromChars(value, bytes, out var consumed, out var written) != OperationStatus.Done
            || consumed != value.Length
            || written <= TimeSize)
        {
            return false;
        }

        var microseconds = BinaryPrimitives.ReadInt64BigEndian(bytes);
        if (microseconds is < 0 or > MaxMicroseconds)
        {
            return false;
        }

        string sessionRef;
        try
        {
            sessionRef = Utf8.GetString(bytes, TimeSize, written - TimeSize);
        }
        catch (DecoderFallbackException)
        {
            return false;
        }

        // PostgreSQL text cannot hold NUL, and no stored ref has control characters.
        if (sessionRef.Length > IngestLimits.MaxRefLength || sessionRef.Any(char.IsControl))
        {
            return false;
        }

        cursor = new SessionCursor(DateTimeOffset.UnixEpoch.AddTicks(microseconds * TimeSpan.TicksPerMicrosecond), sessionRef);
        return true;
    }
}
