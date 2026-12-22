using System.Text.Json;
using Microsoft.Extensions.Options;
using Pulse.Core.Ingest;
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

        // 2. Media type, encoding and size, before and after decompression; then parse.
        var (batch, problem) = await IngestBody.ReadAsync<SpanBatchRequest>(http, IngestLimits.MaxBodyBytes, cancellationToken);
        if (problem is not null)
        {
            return problem;
        }

        // 3. Validate and normalise.
        var receivedAt = time.GetUtcNow();
        var validation = SpanBatchValidator.Validate(batch, receivedAt);
        if (!validation.IsValid)
        {
            return IngestProblems.Invalid(validation.Errors, "The batch is invalid.", "Fix the listed fields; nothing from this batch was stored.");
        }

        // 4. Enqueue. Project and retention come from the key, never from the body.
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
}

/// <summary>Body of a <c>202 Accepted</c> ingest response.</summary>
/// <param name="Accepted">Spans accepted for storage.</param>
internal sealed record IngestAccepted(int Accepted);
