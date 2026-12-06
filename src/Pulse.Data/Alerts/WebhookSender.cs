using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Authentication;
using Pulse.Core.Alerts;

namespace Pulse.Data.Alerts;

/// <summary>Why an attempt to send a webhook failed; stored as its name, never as the receiver's own words.</summary>
public enum WebhookFailure
{
    None,

    /// <summary>The URL is no longer acceptable (for example, an address the policy now refuses).</summary>
    InvalidUrl,

    /// <summary>The host resolved to an address webhooks may not go to.</summary>
    BlockedAddress,

    /// <summary>The host name did not resolve.</summary>
    Dns,

    /// <summary>No connection could be made.</summary>
    Connect,

    /// <summary>The TLS handshake failed, for example on an invalid certificate.</summary>
    Tls,

    /// <summary>No answer within the time allowed.</summary>
    Timeout,

    /// <summary>The receiver answered with a redirect, which is never followed.</summary>
    Redirect,

    /// <summary>The receiver answered with a status other than 2xx.</summary>
    HttpStatus,

    /// <summary>The rule's secret can no longer be read; rotating it fixes this.</summary>
    Secret,
}

/// <summary>The outcome of one attempt.</summary>
public sealed record WebhookResult(WebhookFailure Failure, int? StatusCode)
{
    public bool Delivered => Failure == WebhookFailure.None;

    public static string Name(WebhookFailure failure) => failure switch
    {
        WebhookFailure.None => "none",
        WebhookFailure.InvalidUrl => "invalid_url",
        WebhookFailure.BlockedAddress => "blocked_address",
        WebhookFailure.Dns => "dns",
        WebhookFailure.Connect => "connect",
        WebhookFailure.Tls => "tls",
        WebhookFailure.Timeout => "timeout",
        WebhookFailure.Redirect => "redirect",
        WebhookFailure.HttpStatus => "http_status",
        WebhookFailure.Secret => "secret",
        _ => throw new ArgumentOutOfRangeException(nameof(failure)),
    };
}

/// <summary>Thrown from the connect step when a host must not be reached.</summary>
internal sealed class WebhookRefusedException(WebhookFailure failure) : Exception(WebhookResult.Name(failure))
{
    public WebhookFailure Failure { get; } = failure;
}

/// <summary>
/// Sends webhooks without letting a tenant's URL reach the network Pulse runs
/// in (docs/decisions/0028). The connection step resolves the host itself,
/// refuses it if any address is not allowed, and connects to an address it
/// checked, so a second DNS answer cannot swap it. No proxy, no redirects, no
/// cookies, short timeouts, and the response body is never read.
/// </summary>
public sealed class WebhookSender : IDisposable
{
    public static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);
    public const int MaxBodyBytes = 16 * 1024;
    public const string UserAgent = "Pulse-Webhook/1";

    private readonly HttpClient _http;
    private readonly WebhookAddressPolicy _policy;
    private readonly TimeProvider _time;

    public WebhookSender(WebhookAddressPolicy policy, TimeProvider time)
        : this(policy, time, CreateHandler(policy, ResolveAsync))
    {
    }

    /// <summary>For tests: a handler from <see cref="CreateHandler"/>, set up further.</summary>
    internal WebhookSender(WebhookAddressPolicy policy, TimeProvider time, HttpMessageHandler handler)
    {
        _policy = policy;
        _time = time;
        _http = new HttpClient(handler) { Timeout = RequestTimeout };
    }

    /// <summary>The fenced handler: every connection goes through <see cref="ConnectAsync"/>.</summary>
    internal static SocketsHttpHandler CreateHandler(
        WebhookAddressPolicy policy,
        Func<string, CancellationToken, Task<IPAddress[]>> resolve) => new()
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = ConnectTimeout,
            PooledConnectionLifetime = TimeSpan.FromMinutes(1),
            MaxResponseHeadersLength = 16,
            ConnectCallback = (context, cancellationToken) => ConnectAsync(policy, resolve, context.DnsEndPoint, cancellationToken),
        };

    private static async Task<IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken) =>
        await Dns.GetHostAddressesAsync(host, cancellationToken);

    internal static async ValueTask<Stream> ConnectAsync(
        WebhookAddressPolicy policy,
        Func<string, CancellationToken, Task<IPAddress[]>> resolve,
        DnsEndPoint endpoint,
        CancellationToken cancellationToken)
    {
        IPAddress[] addresses;
        if (IPAddress.TryParse(endpoint.Host.Trim('[', ']'), out var literal))
        {
            addresses = [literal];
        }
        else
        {
            try
            {
                addresses = await resolve(endpoint.Host, cancellationToken);
            }
            catch (SocketException)
            {
                throw new WebhookRefusedException(WebhookFailure.Dns);
            }
        }

        if (addresses.Length == 0)
        {
            throw new WebhookRefusedException(WebhookFailure.Dns);
        }

        // One refused address refuses the host: a name cannot mix a public address with an internal one.
        if (addresses.Any(address => !policy.IsAllowed(address)))
        {
            throw new WebhookRefusedException(WebhookFailure.BlockedAddress);
        }

        SocketException? last = null;
        foreach (var address in addresses)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, endpoint.Port), cancellationToken);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (SocketException exception)
            {
                socket.Dispose();
                last = exception;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        throw last ?? new SocketException((int)SocketError.HostUnreachable);
    }

    /// <summary>One signed attempt. Never throws for the receiver's sake; only when <paramref name="cancellationToken"/> is cancelled.</summary>
    public async Task<WebhookResult> SendAsync(
        string url,
        string secret,
        Guid deliveryId,
        string eventName,
        byte[] body,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        if (_policy.UrlProblem(url, out var target) is not null || target is null || body.Length > MaxBodyBytes)
        {
            return new WebhookResult(WebhookFailure.InvalidUrl, null);
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, target)
        {
            Content = new ByteArrayContent(body),
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrHigher,
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        request.Headers.UserAgent.ParseAdd(UserAgent);
        request.Headers.TryAddWithoutValidation(WebhookSignature.SignatureHeader, WebhookSignature.Sign(secret, _time.GetUtcNow().ToUnixTimeSeconds(), body));
        request.Headers.TryAddWithoutValidation(WebhookSignature.DeliveryHeader, deliveryId.ToString());
        request.Headers.TryAddWithoutValidation(WebhookSignature.EventHeader, eventName);

        try
        {
            // Headers only: the body is never read, so a delivery cannot fetch a page for anyone.
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            var status = (int)response.StatusCode;
            return status switch
            {
                >= 200 and < 300 => new WebhookResult(WebhookFailure.None, status),
                >= 300 and < 400 => new WebhookResult(WebhookFailure.Redirect, status),
                _ => new WebhookResult(WebhookFailure.HttpStatus, status),
            };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new WebhookResult(WebhookFailure.Timeout, null);
        }
        catch (HttpRequestException exception)
        {
            return new WebhookResult(Classify(exception), null);
        }
    }

    private static WebhookFailure Classify(HttpRequestException exception)
    {
        for (Exception? inner = exception; inner is not null; inner = inner.InnerException)
        {
            switch (inner)
            {
                case WebhookRefusedException refused:
                    return refused.Failure;
                case AuthenticationException:
                    return WebhookFailure.Tls;
                case SocketException { SocketErrorCode: SocketError.TimedOut }:
                case TimeoutException:
                    return WebhookFailure.Timeout;
            }
        }

        return exception.HttpRequestError == HttpRequestError.NameResolutionError ? WebhookFailure.Dns : WebhookFailure.Connect;
    }

    public void Dispose() => _http.Dispose();
}
