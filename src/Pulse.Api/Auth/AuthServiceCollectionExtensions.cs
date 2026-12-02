using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;
using Pulse.Data;

namespace Pulse.Api.Auth;

/// <summary>Registers and maps dashboard sign-in (decision 0015).</summary>
internal static class AuthServiceCollectionExtensions
{
    /// <summary>Authorization policy of every dashboard endpoint: a signed-in session.</summary>
    public const string DashboardPolicy = "Dashboard";

    /// <summary>
    /// Adds the session scheme (the default for every request), GitHub OAuth when
    /// configured, antiforgery and a data-protection key ring in PostgreSQL. Reads
    /// <paramref name="configuration"/> once because the OAuth scheme can only be
    /// registered at start-up.
    /// </summary>
    public static IServiceCollection AddPulseDashboardAuth(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<DashboardAuthOptions>().BindConfiguration(DashboardAuthOptions.Section).ValidateOnStart();
        services.AddSingleton<IValidateOptions<DashboardAuthOptions>, DashboardAuthOptionsValidator>();
        var settings = configuration.GetSection(DashboardAuthOptions.Section).Get<DashboardAuthOptions>() ?? new DashboardAuthOptions();

        services.AddDataProtection()
            .SetApplicationName("pulse")
            .PersistKeysToDbContext<PulseDbContext>();

        var authentication = services.AddAuthentication(SessionAuthenticationHandler.SchemeName)
            .AddScheme<SessionAuthenticationOptions, SessionAuthenticationHandler>(SessionAuthenticationHandler.SchemeName, options =>
            {
                options.SecureCookie = settings.SecureCookies;
                options.CookieName = settings.SecureCookies ? "__Host-pulse-session" : "pulse-session";
            });
        if (settings.GitHubEnabled)
        {
            authentication.AddOAuth(GitHubSignIn.SchemeName, "GitHub", options => GitHubSignIn.Configure(options, settings));
        }

        services.AddAntiforgery(options =>
        {
            options.HeaderName = CsrfProtection.HeaderName;
            options.Cookie.Name = settings.SecureCookies ? "__Host-pulse-csrf" : "pulse-csrf";
            options.Cookie.SecurePolicy = settings.SecureCookies ? CookieSecurePolicy.Always : CookieSecurePolicy.None;
            options.Cookie.SameSite = SameSiteMode.Strict;
            options.Cookie.HttpOnly = true;
            options.Cookie.Path = "/";
            options.SuppressXFrameOptionsHeader = true; // the security headers already deny framing
        });

        services.AddAuthorizationBuilder()
            .AddPolicy(DashboardPolicy, policy => policy
                .AddAuthenticationSchemes(SessionAuthenticationHandler.SchemeName)
                .RequireAuthenticatedUser());

        return services;
    }

    public static IEndpointRouteBuilder MapPulseDashboardAuth(this IEndpointRouteBuilder endpoints)
    {
        AuthEndpoints.Map(endpoints.MapGroup(string.Empty).AddEndpointFilter<CsrfProtection>());
        return endpoints;
    }
}
