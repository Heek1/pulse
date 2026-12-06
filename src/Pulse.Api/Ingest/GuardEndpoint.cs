using Microsoft.Extensions.Options;
using Pulse.Data.Budgets;
using Pulse.Data.Redis;

namespace Pulse.Api.Ingest;

/// <summary>
/// <c>GET /v1/guard</c>: the Budget Guard state the SDK acts on (docs/decisions/0026).
/// Like ingest it authenticates with the project's key and reads only Redis; a
/// project without a recent evaluation answers <c>active: false</c>.
/// </summary>
internal static class GuardEndpoint
{
    public const string Path = "/v1/guard";

    public static async Task<IResult> HandleAsync(
        HttpContext http, RedisRateLimiter limiter, GuardStateCache cache, IOptions<IngestOptions> options)
    {
        var settings = options.Value;
        var caller = IngestCaller.From(http.User);

        // Every app process asks every 30 seconds: its own buckets, so the guard never eats into ingest's.
        var buckets = new[]
        {
            new RateLimitBucket($"guard:key:{caller.KeyId:N}", settings.KeyBurst, settings.KeyRequestsPerSecond),
            new RateLimitBucket($"guard:ip:{ApiKeyAuthenticationHandler.ClientAddress(http)}", settings.IpBurst, settings.IpRequestsPerSecond),
        };
        if (await limiter.TryAcquireAsync(buckets) is { } wait)
        {
            return IngestProblems.Result(http, IngestProblems.RateLimited(), wait);
        }

        http.Response.Headers.CacheControl = "no-store";
        return TypedResults.Ok(await cache.ReadAsync(caller.ProjectId));
    }
}
