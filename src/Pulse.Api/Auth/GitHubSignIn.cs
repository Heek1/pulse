using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OAuth;
using Microsoft.Extensions.Options;
using Pulse.Data.Tenancy;

namespace Pulse.Api.Auth;

/// <summary>A sign-in refused for a reason the sign-in page can explain (its code).</summary>
internal sealed class SignInRejectedException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>
/// GitHub OAuth (decision 0015): authorization code with PKCE, no scopes, one
/// profile request, then the token is dropped. The profile is treated as
/// untrusted input and validated before anything is stored.
/// </summary>
internal static partial class GitHubSignIn
{
    public const string SchemeName = "GitHub";

    public const string CallbackPath = "/auth/github/callback";

    /// <summary>The dashboard page that explains a failed sign-in.</summary>
    public const string SignInPage = "/sign-in";

    private const int MaxProfileBytes = 64 * 1024;

    public static void Configure(OAuthOptions options, DashboardAuthOptions settings)
    {
        var github = settings.GitHub;
        options.SignInScheme = SessionAuthenticationHandler.SchemeName;
        options.ClientId = github.ClientId!;
        options.ClientSecret = github.ClientSecret!;
        options.AuthorizationEndpoint = github.AuthorizationEndpoint.AbsoluteUri;
        options.TokenEndpoint = github.TokenEndpoint.AbsoluteUri;
        options.UserInformationEndpoint = github.UserInformationEndpoint.AbsoluteUri;
        options.CallbackPath = CallbackPath;
        options.UsePkce = true;
        options.SaveTokens = false;
        options.Scope.Clear(); // the public profile needs no scope

        // The callback is a top-level GET from GitHub, so Lax is enough; None would need Secure even on localhost.
        options.CorrelationCookie.SameSite = SameSiteMode.Lax;
        options.CorrelationCookie.SecurePolicy = settings.SecureCookies ? CookieSecurePolicy.Always : CookieSecurePolicy.None;

        options.Events = new OAuthEvents
        {
            OnCreatingTicket = OnCreatingTicketAsync,
            OnAccessDenied = context =>
            {
                context.Response.Redirect(ErrorPage("access_denied"));
                context.HandleResponse();
                return Task.CompletedTask;
            },
            OnRemoteFailure = OnRemoteFailureAsync,
        };
    }

    public static string ErrorPage(string code) => $"{SignInPage}?error={Uri.EscapeDataString(code)}";

    /// <summary>Validates a GitHub <c>/user</c> response; <c>null</c> if it is not a usable profile.</summary>
    internal static GitHubProfile? ParseProfile(ReadOnlySpan<byte> json)
    {
        try
        {
            var reader = new Utf8JsonReader(json, new JsonReaderOptions { MaxDepth = 16 });
            using var document = JsonDocument.ParseValue(ref reader);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("id", out var idElement)
                || idElement.ValueKind != JsonValueKind.Number
                || !idElement.TryGetInt64(out var id)
                || id <= 0)
            {
                return null;
            }

            var login = Text(root, "login");
            if (login is null || !LoginPattern().IsMatch(login))
            {
                return null;
            }

            var name = Text(root, "name") is { } raw ? Clean(raw, maxLength: 255) : null;
            var email = Text(root, "email") is { Length: > 2 and <= 320 } address && address.Contains('@') && !address.Any(char.IsControl)
                ? address
                : null;
            var avatar = Text(root, "avatar_url") is { Length: <= 2048 } url
                && Uri.TryCreate(url, UriKind.Absolute, out var parsed) && parsed.Scheme == Uri.UriSchemeHttps
                ? url
                : null;
            return new GitHubProfile(id, login, name, email, avatar);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static async Task OnCreatingTicketAsync(OAuthCreatingTicketContext context)
    {
        var services = context.HttpContext.RequestServices;
        var cancellationToken = context.HttpContext.RequestAborted;
        var profile = await FetchProfileAsync(context, cancellationToken);

        if (!services.GetRequiredService<IOptions<DashboardAuthOptions>>().Value.IsAllowed(profile.Login))
        {
            throw new SignInRejectedException("not_allowed", $"GitHub user '{profile.Login}' is not on this instance's allow-list.");
        }

        var userId = await services.GetRequiredService<UserProvisioner>().SignInAsync(profile, cancellationToken);
        var identity = context.Identity ?? throw new InvalidOperationException("The OAuth handler created no identity.");
        identity.AddClaim(new Claim(ClaimTypes.NameIdentifier, userId.ToString()));
        identity.AddClaim(new Claim(DashboardClaims.Login, profile.Login));
    }

    private static async Task<GitHubProfile> FetchProfileAsync(OAuthCreatingTicketContext context, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, context.Options.UserInformationEndpoint);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", context.AccessToken);
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("Pulse", "1.0"));
        request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");

        // The backchannel buffers at most 10 MB; a profile is a few hundred bytes.
        using var response = await context.Backchannel.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new SignInRejectedException("github_unavailable", $"GitHub answered {(int)response.StatusCode} to the profile request.");
        }

        var body = await response.Content.ReadAsByteArrayAsync(cancellationToken);
        return body.Length <= MaxProfileBytes && ParseProfile(body) is { } profile
            ? profile
            : throw new SignInRejectedException("github_profile_invalid", "GitHub returned a profile Pulse cannot use.");
    }

    private static Task OnRemoteFailureAsync(RemoteFailureContext context)
    {
        var code = context.Failure is SignInRejectedException rejected ? rejected.Code : "sign_in_failed";
        var logger = context.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(GitHubSignIn));
        LogSignInFailed(logger, code, context.Failure);
        context.Response.Redirect(ErrorPage(code));
        context.HandleResponse();
        return Task.CompletedTask;
    }

    private static string? Text(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string? Clean(string value, int maxLength)
    {
        var cleaned = new string([.. value.Where(character => !char.IsControl(character))]).Trim();
        return cleaned.Length == 0 ? null : cleaned[..Math.Min(cleaned.Length, maxLength)];
    }

    // GitHub logins: letters, digits and dashes, at most 39; Enterprise Managed Users add "_shortcode".
    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9_-]{0,38}$", RegexOptions.CultureInvariant)]
    private static partial Regex LoginPattern();

    [LoggerMessage(Level = LogLevel.Warning, Message = "GitHub sign-in failed ({Code})")]
    private static partial void LogSignInFailed(ILogger logger, string code, Exception? exception);
}
