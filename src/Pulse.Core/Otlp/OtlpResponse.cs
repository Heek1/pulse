using System.Globalization;
using System.Text.Json;

namespace Pulse.Core.Otlp;

/// <summary>
/// Bodies of OTLP/HTTP responses, in the encoding of the request: an
/// <c>ExportTraceServiceResponse</c> on success, a <c>google.rpc.Status</c> on failure.
/// </summary>
public static class OtlpResponse
{
    public const string ProtobufContentType = "application/x-protobuf";
    public const string JsonContentType = "application/json";

    /// <summary>gRPC status codes used in failure bodies.</summary>
    public const int InvalidArgument = 3;

    public const int ResourceExhausted = 8;
    public const int Unavailable = 14;

    /// <summary>A success; with rejected spans, a partial success that says why.</summary>
    public static byte[] Success(int rejected, string? message, bool protobuf)
    {
        if (protobuf)
        {
            if (rejected == 0)
            {
                return [];
            }

            var partial = new ProtoWriter().Varint(1, (ulong)rejected);
            if (!string.IsNullOrEmpty(message))
            {
                partial.String(2, message);
            }

            return new ProtoWriter().Bytes(1, partial.ToArray()).ToArray();
        }

        if (rejected == 0)
        {
            return "{}"u8.ToArray();
        }

        // int64 fields are strings in the protobuf JSON mapping.
        return JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["partialSuccess"] = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["rejectedSpans"] = rejected.ToString(CultureInfo.InvariantCulture),
                ["errorMessage"] = message ?? string.Empty,
            },
        });
    }

    /// <summary>A failure.</summary>
    public static byte[] Status(int code, string message, bool protobuf)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (protobuf)
        {
            return new ProtoWriter().Varint(1, (ulong)code).String(2, message).ToArray();
        }

        return JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["code"] = code,
            ["message"] = message,
        });
    }
}
