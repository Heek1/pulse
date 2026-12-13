using System.Globalization;
using System.IO.Compression;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;
using Pulse.Core.IO;
using Pulse.Core.Otlp;
using Pulse.Data.Redis;

namespace Pulse.Api.Ingest;

/// <summary>
/// OTLP over gRPC: <c>TraceService/Export</c>, served on the HTTP/2 port
/// (docs/decisions/0043). The same keys, limits, queue and mapping as
/// <c>POST /v1/traces</c>; only the framing and the way statuses are reported differ.
/// </summary>
internal static class OtlpGrpcEndpoint
{
    public static async Task HandleAsync(
        HttpContext http,
        RedisRateLimiter limiter,
        SpanStreamProducer stream,
        IngestMetrics metrics,
        IOptions<IngestOptions> options,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        // gRPC clients never send another content type; the protocol answers one with HTTP 415.
        if (!GrpcWire.IsGrpc(http.Request.ContentType))
        {
            http.Response.StatusCode = StatusCodes.Status415UnsupportedMediaType;
            return;
        }

        // A successful call's status travels in trailers, which HTTP/1.1 cannot carry.
        if (!http.Response.SupportsTrailers())
        {
            http.Response.StatusCode = StatusCodes.Status426UpgradeRequired;
            return;
        }

        var settings = options.Value;
        var caller = IngestCaller.From(http.User);

        // 1. Rate limits, before reading the message.
        if (await OtlpIngest.RateLimitAsync(http, caller, limiter, settings) is { } wait)
        {
            Fail(http, GrpcWire.ResourceExhausted, "Too many requests for this key; retry after the delay in RetryInfo.", wait);
            return;
        }

        // 2. Compression.
        string? encoding = http.Request.Headers[GrpcWire.EncodingHeader];
        var gzip = string.Equals(encoding, "gzip", StringComparison.OrdinalIgnoreCase);
        if (!gzip && !string.IsNullOrEmpty(encoding) && !string.Equals(encoding, "identity", StringComparison.OrdinalIgnoreCase))
        {
            http.Response.Headers[GrpcWire.AcceptEncodingHeader] = GrpcWire.AcceptedEncodings;
            Fail(http, GrpcWire.Unimplemented, "Supported grpc-encoding values: gzip, identity.");
            return;
        }

        // 3. One message, within the size limit before and after decompression.
        var read = await ReadMessageAsync(http, gzip, cancellationToken);
        if (read.Message is not { } message)
        {
            Fail(http, read.Code, read.Problem!);
            return;
        }

        // 4. Decode.
        OtlpExport export;
        try
        {
            export = OtlpTraces.DecodeProtobuf(message);
        }
        catch (OtlpFormatException exception)
        {
            Fail(http, GrpcWire.InvalidArgument, exception.Message);
            return;
        }

        // 5. Map, validate and queue.
        var stored = await OtlpIngest.StoreAsync(export, caller, IngestMetrics.OtlpGrpc, stream, metrics, settings, time);
        if (stored.RetryAfter is { } retryAfter)
        {
            Fail(http, GrpcWire.Unavailable, "Pulse is catching up on stored spans; retry after the delay in RetryInfo.", retryAfter);
            return;
        }

        // 6. One ExportTraceServiceResponse, then the status in trailers.
        http.Response.StatusCode = StatusCodes.Status200OK;
        http.Response.ContentType = GrpcWire.ContentType;
        var reply = GrpcWire.Frame(OtlpResponse.Success(stored.Rejected, stored.Message, protobuf: true));
        await http.Response.Body.WriteAsync(reply, cancellationToken);
        http.Response.AppendTrailer(GrpcWire.StatusHeader, "0");
    }

    /// <summary>
    /// A trailers-only response: the status goes in the headers, with no message.
    /// With a retry delay, <c>grpc-status-details-bin</c> carries it as a
    /// <c>google.rpc.RetryInfo</c>.
    /// </summary>
    internal static void Fail(HttpContext http, int code, string message, TimeSpan? retryAfter = null)
    {
        var response = http.Response;
        response.StatusCode = StatusCodes.Status200OK;
        response.ContentType = GrpcWire.ContentType;
        response.Headers[GrpcWire.StatusHeader] = code.ToString(CultureInfo.InvariantCulture);
        response.Headers[GrpcWire.MessageHeader] = GrpcWire.PercentEncode(message);
        if (retryAfter is { } delay)
        {
            response.Headers[GrpcWire.DetailsHeader] = GrpcWire.StatusDetails(code, message, delay);
        }
    }

    private static async Task<MessageRead> ReadMessageAsync(HttpContext http, bool gzip, CancellationToken cancellationToken)
    {
        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } sizeFeature)
        {
            // Room for a second prefix, so that a second message is reported as one, not as too large.
            sizeFeature.MaxRequestBodySize = OtlpLimits.MaxBodyBytes + (2 * GrpcWire.PrefixLength);
        }

        var body = http.Request.Body;
        try
        {
            var prefix = new byte[GrpcWire.PrefixLength];
            var count = await body.ReadAtLeastAsync(prefix, GrpcWire.PrefixLength, throwOnEndOfStream: false, cancellationToken);
            if (count == 0)
            {
                return MessageRead.Invalid("The call carried no message.");
            }

            bool compressed;
            uint length;
            try
            {
                (compressed, length) = GrpcWire.ReadPrefix(prefix.AsSpan(0, count));
            }
            catch (OtlpFormatException exception)
            {
                return MessageRead.Invalid(exception.Message);
            }

            if (length > OtlpLimits.MaxBodyBytes)
            {
                return MessageRead.TooLarge;
            }

            if (compressed && !gzip)
            {
                return MessageRead.Invalid("The message is compressed, but the call sets no grpc-encoding.");
            }

            var message = new byte[length];
            await body.ReadExactlyAsync(message, cancellationToken);
            if (await body.ReadAsync(new byte[1], cancellationToken) > 0)
            {
                return MessageRead.Invalid("Send one message per call.");
            }

            return compressed ? await DecompressAsync(message, cancellationToken) : new MessageRead(message, GrpcWire.Ok, null);
        }
        catch (EndOfStreamException)
        {
            return MessageRead.Invalid("The gRPC message ends early.");
        }
        catch (BadHttpRequestException exception) when (exception.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return MessageRead.TooLarge;
        }
    }

    private static async Task<MessageRead> DecompressAsync(byte[] message, CancellationToken cancellationToken)
    {
        using var output = new MemoryStream();
        try
        {
            await using var gzip = new LimitedReadStream(
                new GZipStream(new MemoryStream(message), CompressionMode.Decompress), OtlpLimits.MaxBodyBytes, ownsInner: true);
            await gzip.CopyToAsync(output, cancellationToken);
        }
        catch (PayloadTooLargeException)
        {
            return MessageRead.TooLarge;
        }
        catch (InvalidDataException)
        {
            return MessageRead.Invalid("The message is not valid gzip.");
        }

        return new MessageRead(output.ToArray(), GrpcWire.Ok, null);
    }

    /// <summary>The request's message, or the status to fail the call with.</summary>
    private readonly record struct MessageRead(byte[]? Message, int Code, string? Problem)
    {
        public static MessageRead TooLarge => new(null, GrpcWire.ResourceExhausted,
            $"The message is larger than {OtlpLimits.MaxBodyBytes / (1024 * 1024)} MiB; send smaller batches.");

        public static MessageRead Invalid(string problem) => new(null, GrpcWire.InvalidArgument, problem);
    }
}
