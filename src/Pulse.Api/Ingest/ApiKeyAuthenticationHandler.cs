using System.Globalization;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using Pulse.Core.Otlp;
using Pulse.Data.ApiKeys;
using Pulse.Data.Redis;

namespace Pulse.Api.Ingest;

/// <summary>
/// Authenticates <c>Authorization: Bearer pk_…</c>. The resulting principal carries
/// the project, key and retention class — the only source of tenant identity
/// for ingest. Clients that keep sending invalid keys are refused before any
/// verification work, so failed guesses cannot be used to burn CPU.
/// </summary>
internal sealed class ApiKeyAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    ApiKeyAuthenticator authenticator,
    RedisRateLimiter limiter,
    IOptions<IngestOptions> ingest)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "ApiKey";

    private const string BearerPrefix = "Bearer ";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        string? header = Request.Headers.Authorization;
        if (string.IsNullOrEmpty(header))
        {
            return AuthenticateResult.NoResult();
        }

        Context.Features.Set(new TokenPresented());
        if (!header.StartsWith(BearerPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return AuthenticateResult.Fail("Unsupported authorization scheme.");
        }

        var failures = FailureBucket(Context, ingest.Value);
        if (await limiter.CheckAsync([failures]) is { } wait)
        {
            Context.Features.Set(new AuthenticationThrottled(wait));
            return AuthenticateResult.Fail("Too many failed authentications.");
        }

        var result = await authenticator.AuthenticateAsync(header[BearerPrefix.Length..].Trim(), Context.RequestAborted);
        if (!result.Succeeded)
        {
            await limiter.TryAcquireAsync([failures]);
            return AuthenticateResult.Fail("Invalid API key.");
        }

        var principal = result.Principal!;
        var identity = new ClaimsIdentity(
            [
                new Claim(PulseClaims.ProjectId, principal.ProjectId.ToString("N")),
                new Claim(PulseClaims.KeyId, principal.KeyId.ToString("N")),
                new Claim(PulseClaims.RetentionDays, principal.RetentionDays.ToString(CultureInfo.InvariantCulture)),
            ],
            SchemeName);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName));
    }

    protected override async Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        // A gRPC client reads the outcome from grpc-status, not from the HTTP status.
        if (Request.Path.Equals(GrpcWire.ExportPath, StringComparison.OrdinalIgnoreCase) && GrpcWire.IsGrpc(Request.ContentType))
        {
            if (Context.Features.Get<AuthenticationThrottled>() is { } wait)
            {
                OtlpGrpcEndpoint.Fail(Context, GrpcWire.ResourceExhausted, "Too many failed authentications from this address.", wait.RetryAfter);
            }
            else
            {
                OtlpGrpcEndpoint.Fail(Context, GrpcWire.Unauthenticated, "Send a Pulse project API key: 'authorization: Bearer pk_...'.");
            }

            return;
        }

        if (Context.Features.Get<AuthenticationThrottled>() is { } throttled)
        {
            await IngestProblems.WriteAsync(Context, IngestProblems.TooManyAuthFailures(), throttled.RetryAfter);
            return;
        }

        // RFC 6750 §3: only name an error when a token was actually presented.
        var presented = Context.Features.Get<TokenPresented>() is not null;
        Response.Headers.WWWAuthenticate = presented ? "Bearer realm=\"pulse\", error=\"invalid_token\"" : "Bearer realm=\"pulse\"";
        await IngestProblems.WriteAsync(Context, IngestProblems.Unauthorized(presented));
    }

    internal static RateLimitBucket FailureBucket(HttpContext http, IngestOptions options) =>
        new($"authfail:{ClientAddress(http)}", options.AuthFailuresPerMinute, options.AuthFailuresPerMinute / 60.0);

    internal static string ClientAddress(HttpContext http) =>
        http.Connection.RemoteIpAddress?.ToString() ?? "unknown";

    private sealed record TokenPresented;

    private sealed record AuthenticationThrottled(TimeSpan RetryAfter);
}

/// <summary>Claims of an authenticated ingest request.</summary>
internal static class PulseClaims
{
    public const string ProjectId = "pulse:project";
    public const string KeyId = "pulse:key";
    public const string RetentionDays = "pulse:retention";
}

/// <summary>The authenticated caller of an ingest request.</summary>
internal sealed record IngestCaller(Guid ProjectId, Guid KeyId, short RetentionDays)
{
    public static IngestCaller From(ClaimsPrincipal user) => new(
        Guid.ParseExact(user.FindFirstValue(PulseClaims.ProjectId)!, "N"),
        Guid.ParseExact(user.FindFirstValue(PulseClaims.KeyId)!, "N"),
        short.Parse(user.FindFirstValue(PulseClaims.RetentionDays)!, CultureInfo.InvariantCulture));
}
