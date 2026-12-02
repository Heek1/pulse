namespace Pulse.Hosting;

/// <summary>
/// A tiny HTTP client for container health checks. Pulse images are distroless
/// (no shell, no curl), so the service binary probes itself:
/// <c>dotnet Pulse.Api.dll --probe http://127.0.0.1:8080/readyz</c>.
/// </summary>
public static class HealthProbe
{
    /// <summary>Command-line switch that turns the process into a probe.</summary>
    public const string Switch = "--probe";

    /// <summary>The target answered with a 2xx status.</summary>
    public const int Healthy = 0;

    /// <summary>The target answered with an error status or could not be reached.</summary>
    public const int Unhealthy = 1;

    /// <summary>
    /// The arguments were invalid (<c>EX_USAGE</c>). Exit code 2 is avoided
    /// because Docker reserves it for health checks.
    /// </summary>
    public const int UsageError = 64;

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(3);

    /// <summary>Whether the process was started as a probe.</summary>
    public static bool IsRequested(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        return args is [Switch, ..];
    }

    /// <summary>
    /// Requests the URL given after <see cref="Switch"/> and returns the exit code.
    /// Only plain HTTP to a loopback address is accepted, so the probe cannot be
    /// turned into a request forwarder.
    /// </summary>
    /// <param name="args">Process arguments: <c>--probe &lt;url&gt;</c>.</param>
    /// <param name="error">Where to write diagnostics.</param>
    /// <param name="handler">Optional message handler (tests).</param>
    public static async Task<int> RunAsync(IReadOnlyList<string> args, TextWriter error, HttpMessageHandler? handler = null)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(error);

        if (args is not [Switch, var target] || !TryParseLoopbackHttp(target, out var uri))
        {
            await error.WriteLineAsync($"Usage: {Switch} http://127.0.0.1:<port>/<path> (plain HTTP to a loopback address only)");
            return UsageError;
        }

        using var client = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        client.Timeout = Timeout;

        try
        {
            using var response = await client.GetAsync(uri);
            return response.IsSuccessStatusCode ? Healthy : Unhealthy;
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
        {
            await error.WriteLineAsync($"Probe of {uri} failed: {exception.Message}");
            return Unhealthy;
        }
    }

    private static bool TryParseLoopbackHttp(string value, out Uri uri)
    {
        if (Uri.TryCreate(value, UriKind.Absolute, out var parsed)
            && parsed.Scheme == Uri.UriSchemeHttp
            && parsed.IsLoopback)
        {
            uri = parsed;
            return true;
        }

        uri = null!;
        return false;
    }
}
