using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Pulse.IntegrationTests.Infrastructure;

/// <summary>A request the receiver heard.</summary>
public sealed record ReceivedWebhook(string Path, IReadOnlyDictionary<string, string> Headers, byte[] Body);

/// <summary>
/// An HTTPS endpoint on 127.0.0.1 with a self-signed certificate, standing in
/// for a team's webhook receiver. It records every request and answers with
/// <see cref="Status"/>.
/// </summary>
public sealed class WebhookReceiver : IAsyncDisposable
{
    public const string HookPath = "/hooks/pulse";

    private readonly WebApplication _app;
    private readonly ConcurrentQueue<ReceivedWebhook> _received;

    private WebhookReceiver(WebApplication app, ConcurrentQueue<ReceivedWebhook> received, X509Certificate2 certificate, int port)
    {
        _app = app;
        _received = received;
        Certificate = certificate;
        Port = port;
    }

    public X509Certificate2 Certificate { get; }

    public int Port { get; }

    /// <summary>The status every request is answered with.</summary>
    public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;

    public IReadOnlyList<ReceivedWebhook> Received => [.. _received];

    public static async Task<WebhookReceiver> StartAsync()
    {
        var certificate = CreateCertificate();
        var received = new ConcurrentQueue<ReceivedWebhook>();
        WebhookReceiver? receiver = null;

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrelHttpsConfiguration();
        builder.WebHost.ConfigureKestrel(kestrel =>
            kestrel.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(certificate)));
        var app = builder.Build();
        app.Run(async context =>
        {
            using var body = new MemoryStream();
            await context.Request.Body.CopyToAsync(body, context.RequestAborted);
            var headers = context.Request.Headers.ToDictionary(header => header.Key, header => header.Value.ToString(), StringComparer.OrdinalIgnoreCase);
            received.Enqueue(new ReceivedWebhook(context.Request.Path.Value ?? string.Empty, headers, body.ToArray()));

            var status = receiver?.Status ?? HttpStatusCode.OK;
            context.Response.StatusCode = (int)status;
            if ((int)status is >= 300 and < 400)
            {
                context.Response.Headers.Location = $"https://127.0.0.1:{context.Connection.LocalPort}/elsewhere";
            }

            await context.Response.WriteAsync("receiver body that must never be read", context.RequestAborted);
        });
        await app.StartAsync();

        var address = app.Services.GetRequiredService<IServer>().Features.GetRequiredFeature<IServerAddressesFeature>().Addresses.First();
        receiver = new WebhookReceiver(app, received, certificate, new Uri(address).Port);
        return receiver;
    }

    /// <summary>The hook's URL, under <paramref name="host"/>.</summary>
    public string Url(string host = "127.0.0.1") => $"https://{host}:{Port}{HookPath}";

    /// <summary>Accepts this receiver's certificate and nothing else.</summary>
    public bool Accepts(X509Certificate? certificate) =>
        certificate is not null && certificate.GetCertHashString() == Certificate.GetCertHashString();

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
        Certificate.Dispose();
    }

    private static X509Certificate2 CreateCertificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=hooks.example.com", key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("hooks.example.com");
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));

        // Through PKCS#12 so the private key is usable by the TLS stack on every platform.
        return X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pfx), password: null);
    }
}
