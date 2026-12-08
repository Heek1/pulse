using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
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

    /// <summary>
    /// Encrypts each key with the operator's certificate before it is stored, so a copy of the
    /// database alone opens no provider key or webhook secret (decision 0039).
    /// Does nothing when no certificate is configured.
    /// </summary>
    /// <exception cref="InvalidOperationException">The configured certificate cannot be used.</exception>
    public static IServiceCollection AddPulseKeyRingCertificate(this IServiceCollection services, IConfiguration configuration)
    {
        if (KeyRingCertificates.Load(configuration) is { } certificates)
        {
            services.AddDataProtection()
                .ProtectKeysWithCertificate(certificates.Current)
                .UnprotectKeysWithAnyCertificate([.. certificates.All]);
        }

        return services;
    }
}
