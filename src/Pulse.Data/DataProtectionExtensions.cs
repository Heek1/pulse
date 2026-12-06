using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;

namespace Pulse.Data;

/// <summary>The one data-protection key ring the API and the workers share.</summary>
public static class DataProtectionExtensions
{
    /// <summary>Changing it makes every protected value unreadable: session cookies, OAuth state and webhook secrets.</summary>
    public const string ApplicationName = "pulse";

    /// <summary>Keys are kept in PostgreSQL, so every API replica and worker can read what another protected.</summary>
    public static IDataProtectionBuilder AddPulseDataProtection(this IServiceCollection services) =>
        services.AddDataProtection()
            .SetApplicationName(ApplicationName)
            .PersistKeysToDbContext<PulseDbContext>();
}
