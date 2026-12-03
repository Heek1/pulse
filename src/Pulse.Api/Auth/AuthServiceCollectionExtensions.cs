using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;
using Pulse.Api.Management;
using Pulse.Data;

namespace Pulse.Api.Auth;

/// <summary>Registers and maps dashboard sign-in (decision 0015).</summary>
internal static class AuthServiceCollectionExtensions
{
    /// <summary>Authorization policy of every dashboard endpoint: a signed-in session.</summary>
    public const string DashboardPolicy = "Dashboard";

    /// <summary>
    /// Adds the session scheme (the default for every request), GitHub OAuth when
    /// configured, and a data-protection key ring in PostgreSQL. Reads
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
                options.CookieName = settings.HostPrefixedCookies ? "__Host-pulse-session" : "pulse-session";
            });
        if (settings.GitHubEnabled)
        {
            authentication.AddOAuth(GitHubSignIn.SchemeName, "GitHub", options => GitHubSignIn.Configure(options, settings));
        }

        services.AddAuthorizationBuilder()
            .AddPolicy(DashboardPolicy, policy => policy
                .AddAuthenticationSchemes(SessionAuthenticationHandler.SchemeName)
                .RequireAuthenticatedUser());

        return services;
    }

    /// <summary>Maps sign-in and the management API, every route CSRF-protected.</summary>
    public static IEndpointRouteBuilder MapPulseDashboard(this IEndpointRouteBuilder endpoints)
    {
        var dashboard = endpoints.MapGroup(string.Empty).AddEndpointFilter<CsrfProtection>();
        AuthEndpoints.Map(dashboard);
        ManagementEndpoints.Map(dashboard);
        return endpoints;
    }
}
