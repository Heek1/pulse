using System.IO.Compression;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;
using Pulse.Core.Ingest;
using Pulse.Core.IO;
using Pulse.Data.Redis;

namespace Pulse.Api.Ingest;

/// <summary>
/// <c>POST /v1/spans</c>: authenticate, limit, validate, enqueue, answer <c>202</c>.
/// PostgreSQL is never touched here; workers store the batch.
/// </summary>
internal static class IngestEndpoint
{
    public const string Path = "/v1/spans";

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

        // 1. Rate limits: cheapest rejection first, before reading the body.
        var buckets = new[]
        {
            new RateLimitBucket($"key:{caller.KeyId:N}", settings.KeyBurst, settings.KeyRequestsPerSecond),
            new RateLimitBucket($"ip:{ApiKeyAuthenticationHandler.ClientAddress(http)}", settings.IpBurst, settings.IpRequestsPerSecond),
        };
        if (await limiter.TryAcquireAsync(buckets) is { } wait)
        {
            return IngestProblems.Result(http, IngestProblems.RateLimited(), wait);
        }

        // 2. Media type and encoding.
        if (!http.Request.HasJsonContentType())
        {
            return IngestProblems.Result(http, IngestProblems.UnsupportedMediaType("Send 'Content-Type: application/json'."));
        }

        if (!TryGetEncoding(http.Request, out var gzip))
        {
            return IngestProblems.Result(http, IngestProblems.UnsupportedMediaType("Supported 'Content-Encoding' values: gzip, identity."));
        }

        // 3. Size, before and after decompression.
        if (http.Request.ContentLength > IngestLimits.MaxBodyBytes)
        {
            return IngestProblems.Result(http, IngestProblems.PayloadTooLarge());
        }

        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } sizeFeature)
        {
            sizeFeature.MaxRequestBodySize = IngestLimits.MaxBodyBytes;
        }

        // 4. Parse.
        SpanBatchRequest? batch;
        try
        {
            Stream body = new LimitedReadStream(http.Request.Body, IngestLimits.MaxBodyBytes, ownsInner: false);
            if (gzip)
            {
                body = new LimitedReadStream(new GZipStream(body, CompressionMode.Decompress), IngestLimits.MaxBodyBytes, ownsInner: true);
            }

            await using (body)
            {
                batch = await JsonSerializer.DeserializeAsync<SpanBatchRequest>(body, IngestJson.Request, cancellationToken);
            }
        }
        catch (PayloadTooLargeException)
        {
            return IngestProblems.Result(http, IngestProblems.PayloadTooLarge());
        }
        catch (BadHttpRequestException exception) when (exception.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return IngestProblems.Result(http, IngestProblems.PayloadTooLarge());
        }
        catch (InvalidDataException)
        {
            return IngestProblems.Result(http, IngestProblems.InvalidGzip());
        }
        catch (JsonException exception)
        {
            return IngestProblems.Result(http, IngestProblems.InvalidJson(exception.Path));
        }

        // 5. Validate and normalise.
        var receivedAt = time.GetUtcNow();
        var validation = SpanBatchValidator.Validate(batch, receivedAt);
        if (!validation.IsValid)
        {
            return TypedResults.ValidationProblem(
                validation.Errors.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal),
                detail: "Fix the listed fields; nothing from this batch was stored.",
                title: "The batch is invalid.",
                type: "https://github.com/Heek1/pulse/blob/main/docs/api/ingest.md#validation_failed",
                extensions: new Dictionary<string, object?>(StringComparer.Ordinal) { ["code"] = "validation_failed" });
        }

        // 6. Enqueue. Project and retention come from the key, never from the body.
        var envelope = new IngestEnvelope(
            IngestEnvelope.CurrentVersion, caller.ProjectId, caller.RetentionDays, caller.KeyId, receivedAt, validation.Spans);
        var payload = JsonSerializer.SerializeToUtf8Bytes(envelope, IngestJson.Envelope);
        if (await stream.TryAppendAsync(caller.ProjectId, payload, settings.MaxBacklog) is null)
        {
            return IngestProblems.Result(http, IngestProblems.Backpressure(), TimeSpan.FromSeconds(settings.BackpressureRetryAfterSeconds));
        }

        metrics.Accepted(IngestMetrics.Pulse, validation.Spans.Count);
        return TypedResults.Accepted((string?)null, new IngestAccepted(validation.Spans.Count));
    }

    internal static bool TryGetEncoding(HttpRequest request, out bool gzip)
    {
        gzip = false;
        var encodings = request.Headers.ContentEncoding;
        if (encodings.Count == 0)
        {
            return true;
        }

        if (encodings.Count > 1)
        {
            return false;
        }

        var encoding = encodings[0]?.Trim();
        if (string.Equals(encoding, "gzip", StringComparison.OrdinalIgnoreCase))
        {
            gzip = true;
            return true;
        }

        return string.Equals(encoding, "identity", StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>Body of a <c>202 Accepted</c> ingest response.</summary>
/// <param name="Accepted">Spans accepted for storage.</param>
internal sealed record IngestAccepted(int Accepted);
