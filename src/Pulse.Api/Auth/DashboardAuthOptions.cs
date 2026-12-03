using Microsoft.Extensions.Options;

namespace Pulse.Api.Auth;

/// <summary>Dashboard sign-in settings, section <c>Pulse:Auth</c> (decision 0015).</summary>
internal sealed class DashboardAuthOptions
{
    public const string Section = "Pulse:Auth";

    /// <summary>
    /// Where people open the dashboard, e.g. <c>https://pulse.example.com</c>; the
    /// API is reached through it. The OAuth redirect URI is built from this value,
    /// never from request headers.
    /// </summary>
    public Uri? PublicUrl { get; set; }

    /// <summary>When not empty, only these GitHub logins may sign in (case-insensitive).</summary>
    public string[] AllowedLogins { get; set; } = [];

    public GitHubSettings GitHub { get; set; } = new();

    public bool GitHubEnabled => !string.IsNullOrWhiteSpace(GitHub.ClientId);

    /// <summary>A dashboard on this machine over plain http: development and end-to-end tests only.</summary>
    public bool IsLocal => PublicUrl is { IsAbsoluteUri: true, Scheme: "http", IsLoopback: true };

    /// <summary>
    /// Cookies are always <c>Secure</c>. Their names carry the <c>__Host-</c> prefix
    /// everywhere except a local http dashboard, where Chrome refuses prefixed cookies.
    /// </summary>
    public bool HostPrefixedCookies => !IsLocal;

    public bool IsAllowed(string login) =>
        AllowedLogins.Length == 0 || AllowedLogins.Contains(login, StringComparer.OrdinalIgnoreCase);
}

/// <summary>The GitHub OAuth App and its endpoints (GitHub Enterprise Server, or a fake GitHub in tests).</summary>
internal sealed class GitHubSettings
{
    public string? ClientId { get; set; }

    public string? ClientSecret { get; set; }

    public Uri AuthorizationEndpoint { get; set; } = new("https://github.com/login/oauth/authorize");

    public Uri TokenEndpoint { get; set; } = new("https://github.com/login/oauth/access_token");

    public Uri UserInformationEndpoint { get; set; } = new("https://api.github.com/user");
}

/// <summary>Fails start-up on settings that would make sign-in insecure or broken.</summary>
internal sealed class DashboardAuthOptionsValidator : IValidateOptions<DashboardAuthOptions>
{
    public ValidateOptionsResult Validate(string? name, DashboardAuthOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var errors = Errors(options).ToList();
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }

    private static IEnumerable<string> Errors(DashboardAuthOptions options)
    {
        if (options.PublicUrl is { } url)
        {
            if (!url.IsAbsoluteUri || url.Scheme is not ("http" or "https") || url.AbsolutePath != "/"
                || url.Query.Length > 0 || url.Fragment.Length > 0 || url.UserInfo.Length > 0)
            {
                yield return "Pulse:Auth:PublicUrl must be an origin such as https://pulse.example.com (no path, query or credentials).";
            }
            else if (url.Scheme == "http" && !url.IsLoopback)
            {
                yield return "Pulse:Auth:PublicUrl must use https; plain http is only allowed for localhost.";
            }
        }

        if (!options.GitHubEnabled)
        {
            yield break;
        }

        if (string.IsNullOrWhiteSpace(options.GitHub.ClientSecret))
        {
            yield return "Pulse:Auth:GitHub:ClientSecret is required when a ClientId is set.";
        }

        if (options.PublicUrl is null)
        {
            yield return "Pulse:Auth:PublicUrl is required for GitHub sign-in (the callback is {PublicUrl}/auth/github/callback).";
        }

        foreach (var (setting, endpoint) in new[]
        {
            ("AuthorizationEndpoint", options.GitHub.AuthorizationEndpoint),
            ("TokenEndpoint", options.GitHub.TokenEndpoint),
            ("UserInformationEndpoint", options.GitHub.UserInformationEndpoint),
        })
        {
            var secure = endpoint is { IsAbsoluteUri: true, Scheme: "https" };
            var localHttp = endpoint is { IsAbsoluteUri: true, Scheme: "http" } && options.IsLocal;
            if (!secure && !localHttp)
            {
                yield return $"Pulse:Auth:GitHub:{setting} must be an absolute https URL.";
            }
        }
    }
}
