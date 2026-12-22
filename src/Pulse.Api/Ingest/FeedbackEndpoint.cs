using Microsoft.Extensions.Options;
using Pulse.Core.Feedback;
using Pulse.Data.Feedback;
using Pulse.Data.Redis;

namespace Pulse.Api.Ingest;

/// <summary>
/// <c>POST /v1/feedback</c>: what a person thought of a trace's answer
/// (docs/decisions/0051). It comes at the pace of people clicking, so it is stored
/// at once and not through the stream; <c>204</c> means it is stored.
/// </summary>
internal static class FeedbackEndpoint
{
    public const string Path = "/v1/feedback";

    public static async Task<IResult> HandleAsync(
        HttpContext http, RedisRateLimiter limiter, FeedbackStore store, IOptions<IngestOptions> options, CancellationToken cancellationToken)
    {
        var settings = options.Value;
        var caller = IngestCaller.From(http.User);

        // Its own buckets: a busy ingest never refuses feedback, nor the other way round.
        var buckets = new[]
        {
            new RateLimitBucket($"feedback:key:{caller.KeyId:N}", settings.KeyBurst, settings.KeyRequestsPerSecond),
            new RateLimitBucket($"feedback:ip:{ApiKeyAuthenticationHandler.ClientAddress(http)}", settings.IpBurst, settings.IpRequestsPerSecond),
        };
        if (await limiter.TryAcquireAsync(buckets) is { } wait)
        {
            return IngestProblems.Result(http, IngestProblems.RateLimited(), wait);
        }

        var (request, problem) = await IngestBody.ReadAsync<FeedbackRequest>(http, FeedbackRules.MaxBodyBytes, cancellationToken);
        if (problem is not null)
        {
            return problem;
        }

        var validation = FeedbackRules.Validate(request);
        if (validation.Feedback is not { } feedback)
        {
            return IngestProblems.Invalid(validation.Errors, "The feedback is invalid.", "Fix the listed fields; nothing was stored.");
        }

        await store.SaveAsync(caller.ProjectId, caller.RetentionDays, feedback, cancellationToken);
        return TypedResults.NoContent();
    }
}
