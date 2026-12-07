using Microsoft.Extensions.DependencyInjection.Extensions;
using Pulse.Data;
using Pulse.Data.Replay;

namespace Pulse.Api.Replay;

/// <summary>Registers Replay and the projects' provider keys (docs/decisions/0035).</summary>
internal static class ReplayServiceCollectionExtensions
{
    public static IServiceCollection AddPulseReplay(this IServiceCollection services)
    {
        services.AddPulseDataProtection();
        services.TryAddSingleton<ProviderKeyVault>();
        return services;
    }
}
