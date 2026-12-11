using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace Pulse.Core.Otlp;

/// <summary>
/// The parts of the gRPC protocol over HTTP/2 that OTLP's one unary method needs
/// (docs/decisions/0043): the message prefix, status codes, percent-encoded status
/// messages, and the binary status details that carry a retry delay.
/// </summary>
public static class GrpcWire
{
    /// <summary>The path of <c>opentelemetry.proto.collector.trace.v1.TraceService/Export</c>.</summary>
    public const string ExportPath = "/opentelemetry.proto.collector.trace.v1.TraceService/Export";

    public const string ContentType = "application/grpc";
    public const string StatusHeader = "grpc-status";
    public const string MessageHeader = "grpc-message";
    public const string DetailsHeader = "grpc-status-details-bin";
    public const string EncodingHeader = "grpc-encoding";
    public const string AcceptEncodingHeader = "grpc-accept-encoding";
    public const string AcceptedEncodings = "gzip,identity";

    /// <summary>Bytes before each message: a compressed flag and a big-endian length.</summary>
    public const int PrefixLength = 5;

    // Status codes (grpc/doc/statuscodes.md).
    public const int Ok = 0;
    public const int InvalidArgument = 3;
    public const int ResourceExhausted = 8;
    public const int Unimplemented = 12;
    public const int Unavailable = 14;
    public const int Unauthenticated = 16;

    private const string RetryInfoType = "type.googleapis.com/google.rpc.RetryInfo";

    /// <summary>Whether a request's content type is gRPC with protobuf messages.</summary>
    public static bool IsGrpc(string? contentType)
    {
        if (string.IsNullOrEmpty(contentType))
        {
            return false;
        }

        var mediaType = contentType.AsSpan();
        var parameters = mediaType.IndexOf(';');
        if (parameters >= 0)
        {
            mediaType = mediaType[..parameters];
        }

        mediaType = mediaType.Trim();
        return mediaType.Equals(ContentType, StringComparison.OrdinalIgnoreCase)
            || mediaType.Equals("application/grpc+proto", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Reads a message prefix: whether the message is compressed, and its length.</summary>
    /// <exception cref="OtlpFormatException">The compressed flag is neither 0 nor 1.</exception>
    public static (bool Compressed, uint Length) ReadPrefix(ReadOnlySpan<byte> prefix)
    {
        if (prefix.Length < PrefixLength)
        {
            throw new OtlpFormatException("The gRPC message prefix ends early.");
        }

        if (prefix[0] > 1)
        {
            throw new OtlpFormatException("The gRPC message prefix has an unknown compressed flag.");
        }

        return (prefix[0] == 1, BinaryPrimitives.ReadUInt32BigEndian(prefix[1..PrefixLength]));
    }

    /// <summary>An uncompressed message with its prefix.</summary>
    public static byte[] Frame(ReadOnlySpan<byte> message)
    {
        var frame = new byte[PrefixLength + message.Length];
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(1, 4), (uint)message.Length);
        message.CopyTo(frame.AsSpan(PrefixLength));
        return frame;
    }

    /// <summary>
    /// A status message as <c>grpc-message</c> carries it: UTF-8, with every byte
    /// outside printable ASCII, and <c>%</c> itself, percent-encoded.
    /// </summary>
    public static string PercentEncode(string message)
    {
        ArgumentNullException.ThrowIfNull(message);
        var text = new StringBuilder(message.Length);
        foreach (var b in Encoding.UTF8.GetBytes(message))
        {
            if (b is >= 0x20 and <= 0x7E and not (byte)'%')
            {
                text.Append((char)b);
            }
            else
            {
                text.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
            }
        }

        return text.ToString();
    }

    /// <summary>
    /// <c>grpc-status-details-bin</c>: a <c>google.rpc.Status</c> with a
    /// <c>google.rpc.RetryInfo</c>, base64 without padding. OTLP exporters wait
    /// the retry delay before trying again.
    /// </summary>
    public static string StatusDetails(int code, string message, TimeSpan retryDelay)
    {
        ArgumentNullException.ThrowIfNull(message);
        var seconds = Math.Max(1L, (long)Math.Ceiling(retryDelay.TotalSeconds));
        var duration = new ProtoWriter().Varint(1, (ulong)seconds).ToArray();
        var retryInfo = new ProtoWriter().Bytes(1, duration).ToArray();
        var any = new ProtoWriter().String(1, RetryInfoType).Bytes(2, retryInfo).ToArray();
        var status = new ProtoWriter().Varint(1, (ulong)code).String(2, message).Bytes(3, any).ToArray();
        return Convert.ToBase64String(status).TrimEnd('=');
    }
}
