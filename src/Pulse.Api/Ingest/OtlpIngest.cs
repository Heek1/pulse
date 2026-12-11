using System.Text.Json;
using Pulse.Core.Ingest;
using Pulse.Core.Otlp;
using Pulse.Data.Redis;

namespace Pulse.Api.Ingest;

/// <summary>
/// What OTLP over HTTP and over gRPC share (docs/decisions/0030, 0043): the rate
/// limits checked before the body is read, and the mapping, validation and
/// queueing of decoded spans.
/// </summary>
internal static class OtlpIngest
{
    /// <summary>How long to wait when the key or the address is over its limit; <c>null</c> to go ahead.</summary>
    public static Task<TimeSpan?> RateLimitAsync(HttpContext http, IngestCaller caller, RedisRateLimiter limiter, IngestOptions settings)
    {
        var buckets = new[]
        {
            new RateLimitBucket($"key:{caller.KeyId:N}", settings.KeyBurst, settings.KeyRequestsPerSecond),
            new RateLimitBucket($"ip:{ApiKeyAuthenticationHandler.ClientAddress(http)}", settings.IpBurst, settings.IpRequestsPerSecond),
        };
        return limiter.TryAcquireAsync(buckets);
    }

    /// <summary>
    /// Maps and validates span by span, then queues the valid spans in envelopes the
    /// size of a <c>/v1/spans</c> batch. If the queue is full part-way, the exporter
    /// retries the whole request; storage ignores spans it already has.
    /// </summary>
    public static async Task<OtlpStored> StoreAsync(
        OtlpExport export,
        IngestCaller caller,
        string protocol,
        SpanStreamProducer stream,
        IngestMetrics metrics,
        IngestOptions settings,
        TimeProvider time)
    {
        var receivedAt = time.GetUtcNow();
        var validation = SpanBatchValidator.ValidateEach([.. export.Spans.Select(GenAiSpans.ToRequest)], receivedAt);
        var rejected = validation.Rejected + export.Dropped;
        var message = export.Dropped > 0
            ? $"Only the first {OtlpLimits.MaxSpans} spans of a request are read; send smaller batches."
            : validation.FirstProblem;

        foreach (var chunk in validation.Spans.Chunk(IngestLimits.MaxSpans))
        {
            var envelope = new IngestEnvelope(IngestEnvelope.CurrentVersion, caller.ProjectId, caller.RetentionDays, caller.KeyId, receivedAt, chunk);
            var payload = JsonSerializer.SerializeToUtf8Bytes(envelope, IngestJson.Envelope);
            if (await stream.TryAppendAsync(caller.ProjectId, payload, settings.MaxBacklog) is null)
            {
                return new OtlpStored(rejected, message, TimeSpan.FromSeconds(settings.BackpressureRetryAfterSeconds));
            }

            metrics.Accepted(protocol, chunk.Length);
        }

        metrics.Rejected(protocol, rejected);
        return new OtlpStored(rejected, message, RetryAfter: null);
    }
}

/// <summary>
/// What became of an OTLP request's spans: how many were left out and the first
/// reason, or, with <see cref="RetryAfter"/>, that the queue was full.
/// </summary>
internal sealed record OtlpStored(int Rejected, string? Message, TimeSpan? RetryAfter);
