using Microsoft.AspNetCore.Diagnostics;
using Npgsql;
using StackExchange.Redis;

namespace Pulse.Api.Ingest;

/// <summary>
/// Turns data-store outages into <c>503</c> with <c>Retry-After</c>, so SDKs keep
/// their batch and retry instead of dropping it. Other exceptions fall through
/// to the default handler, which answers a bare <c>500</c> problem without
/// details. Nothing about the failure is sent to the client.
/// </summary>
internal sealed partial class StoreUnavailableExceptionHandler(ILogger<StoreUnavailableExceptionHandler> logger) : IExceptionHandler
{
    private static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(5);

    public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        if (exception is not (RedisException or RedisTimeoutException or NpgsqlException or TimeoutException))
        {
            return false;
        }

        LogUnavailable(logger, exception, httpContext.Request.Path);
        await IngestProblems.WriteAsync(httpContext, IngestProblems.Unavailable(), RetryAfter);
        return true;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Data store unavailable while serving {Path}")]
    private static partial void LogUnavailable(ILogger logger, Exception exception, PathString path);
}
