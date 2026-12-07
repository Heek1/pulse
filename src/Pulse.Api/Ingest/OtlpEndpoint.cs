using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using Pulse.Core.Ingest;
using Pulse.Core.Otlp;
using Pulse.Data.Redis;

namespace Pulse.Api.Ingest;

/// <summary>
/// <c>POST /v1/traces</c>: OTLP/HTTP trace export, in protobuf or JSON
/// (docs/decisions/0030). Same keys, limits and queue as <c>/v1/spans</c>; spans
/// are mapped from the GenAI semantic conventions and checked one by one, so a
/// bad span is reported as a partial success instead of failing the export.
/// </summary>
internal static class OtlpEndpoint
{
    public const string Path = "/v1/traces";

    public static async Task<IResult> HandleAsync(
        HttpContext http,
        RedisRateLimiter limiter,
        SpanStreamProducer stream,
        IngestMetrics metrics,
        IOptions<IngestOptions> options,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        var settings = options.Value;
        var caller = IngestCaller.From(http.User);

        // The media type decides the encoding of the response too; JSON when unknown.
        var mediaType = MediaTypeHeaderValue.TryParse(http.Request.ContentType, out var media) ? media.MediaType.Value : null;
        var protobuf = string.Equals(mediaType, OtlpResponse.ProtobufContentType, StringComparison.OrdinalIgnoreCase);
        var known = protobuf || string.Equals(mediaType, OtlpResponse.JsonContentType, StringComparison.OrdinalIgnoreCase);

        // 1. Rate limits, before reading the body.
        var buckets = new[]
        {
            new RateLimitBucket($"key:{caller.KeyId:N}", settings.KeyBurst, settings.KeyRequestsPerSecond),
            new RateLimitBucket($"ip:{ApiKeyAuthenticationHandler.ClientAddress(http)}", settings.IpBurst, settings.IpRequestsPerSecond),
        };
        if (await limiter.TryAcquireAsync(buckets) is { } wait)
        {
            return Failure(http, StatusCodes.Status429TooManyRequests, OtlpResponse.ResourceExhausted,
                "Too many requests for this key; retry after the time in Retry-After.", protobuf, wait);
        }

        // 2. Media type and encoding.
        if (!known)
        {
            return Failure(http, StatusCodes.Status415UnsupportedMediaType, OtlpResponse.InvalidArgument,
                "Send 'Content-Type: application/x-protobuf' or 'application/json'.", protobuf);
        }

        if (!IngestEndpoint.TryGetEncoding(http.Request, out var gzip))
        {
            return Failure(http, StatusCodes.Status415UnsupportedMediaType, OtlpResponse.InvalidArgument,
                "Supported 'Content-Encoding' values: gzip, identity.", protobuf);
        }

        // 3. Read the body, within the size limit before and after decompression.
        if (http.Request.ContentLength > OtlpLimits.MaxBodyBytes)
        {
            return TooLarge(http, protobuf);
        }

        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } sizeFeature)
        {
            sizeFeature.MaxRequestBodySize = OtlpLimits.MaxBodyBytes;
        }

        using var buffer = new MemoryStream();
        try
        {
            Stream body = new LimitedReadStream(http.Request.Body, OtlpLimits.MaxBodyBytes, ownsInner: false);
            if (gzip)
            {
                body = new LimitedReadStream(new GZipStream(body, CompressionMode.Decompress), OtlpLimits.MaxBodyBytes, ownsInner: true);
            }

            await using (body)
            {
                await body.CopyToAsync(buffer, cancellationToken);
            }
        }
        catch (PayloadTooLargeException)
        {
            return TooLarge(http, protobuf);
        }
        catch (BadHttpRequestException exception) when (exception.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return TooLarge(http, protobuf);
        }
        catch (InvalidDataException)
        {
            return Invalid(http, "The body is not valid gzip.", protobuf);
        }

        // 4. Decode.
        OtlpExport export;
        try
        {
            if (protobuf)
            {
                export = OtlpTraces.DecodeProtobuf(buffer.GetBuffer().AsSpan(0, (int)buffer.Length));
            }
            else
            {
                using var document = JsonDocument.Parse(buffer.GetBuffer().AsMemory(0, (int)buffer.Length), new JsonDocumentOptions { MaxDepth = 64 });
                export = OtlpTraces.DecodeJson(document.RootElement);
            }
        }
        catch (OtlpFormatException exception)
        {
            return Invalid(http, exception.Message, protobuf);
        }
        catch (JsonException)
        {
            return Invalid(http, "The body is not valid JSON.", protobuf);
        }

        // 5. Map and validate span by span.
        var receivedAt = time.GetUtcNow();
        var validation = SpanBatchValidator.ValidateEach([.. export.Spans.Select(GenAiSpans.ToRequest)], receivedAt);
        var rejected = validation.Rejected + export.Dropped;
        var message = export.Dropped > 0
            ? $"Only the first {OtlpLimits.MaxSpans} spans of a request are read; send smaller batches."
            : validation.FirstProblem;

        // 6. Enqueue in envelopes the size of a /v1/spans batch. If the queue is full part-way,
        //    the exporter retries the whole request; storage ignores spans it already has.
        foreach (var chunk in validation.Spans.Chunk(IngestLimits.MaxSpans))
        {
            var envelope = new IngestEnvelope(IngestEnvelope.CurrentVersion, caller.ProjectId, caller.RetentionDays, caller.KeyId, receivedAt, chunk);
            var payload = JsonSerializer.SerializeToUtf8Bytes(envelope, IngestJson.Envelope);
            if (await stream.TryAppendAsync(caller.ProjectId, payload, settings.MaxBacklog) is null)
            {
                return Failure(http, StatusCodes.Status503ServiceUnavailable, OtlpResponse.Unavailable,
                    "Pulse is catching up on stored spans; retry after the time in Retry-After.", protobuf,
                    TimeSpan.FromSeconds(settings.BackpressureRetryAfterSeconds));
            }

            metrics.Accepted(IngestMetrics.Otlp, chunk.Length);
        }

        metrics.Rejected(rejected);
        return Body(OtlpResponse.Success(rejected, message, protobuf), StatusCodes.Status200OK, protobuf);
    }

    private static OtlpResult Invalid(HttpContext http, string message, bool protobuf) =>
        Failure(http, StatusCodes.Status400BadRequest, OtlpResponse.InvalidArgument, message, protobuf);

    private static OtlpResult TooLarge(HttpContext http, bool protobuf) =>
        Failure(http, StatusCodes.Status413PayloadTooLarge, OtlpResponse.InvalidArgument,
            $"The body is larger than {OtlpLimits.MaxBodyBytes / (1024 * 1024)} MiB; send smaller batches.", protobuf);

    private static OtlpResult Failure(HttpContext http, int status, int code, string message, bool protobuf, TimeSpan? retryAfter = null)
    {
        if (retryAfter is { } delay)
        {
            http.Response.Headers.RetryAfter = Math.Max(1, (int)Math.Ceiling(delay.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
        }

        return Body(OtlpResponse.Status(code, message, protobuf), status, protobuf);
    }

    private static OtlpResult Body(byte[] body, int status, bool protobuf) =>
        new(body, status, protobuf ? OtlpResponse.ProtobufContentType : OtlpResponse.JsonContentType);

    /// <summary>A status code with a body of the request's encoding.</summary>
    private sealed class OtlpResult(byte[] body, int status, string contentType) : IResult
    {
        public Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.StatusCode = status;
            httpContext.Response.ContentType = contentType;
            httpContext.Response.ContentLength = body.Length;
            return body.Length == 0 ? Task.CompletedTask : httpContext.Response.Body.WriteAsync(body).AsTask();
        }
    }
}
