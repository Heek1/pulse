using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Pulse.Data.Replay;

/// <summary>Registers the provider clients, their options and the projects' provider keys (docs/decisions/0035).</summary>
public static class ReplayServiceCollectionExtensions
{
    /// <summary>Used by Replay in the API and by the judge in the worker (docs/decisions/0044).</summary>
    public static IServiceCollection AddPulseReplay(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddOptions<ReplayOptions>()
            .BindConfiguration(ReplayOptions.Section)
            .ValidateDataAnnotations()
            .ValidateOnStart();

        services.AddPulseDataProtection();
        services.TryAddSingleton<ProviderKeyVault>();

        // Every call to a provider leaves through the fence: public addresses only,
        // no proxy or redirects, at most 1 MiB read back.
        services.AddHttpClient(ReplayHttp.ClientName)
            .ConfigurePrimaryHttpMessageHandler(() => ReplayHttp.CreateHandler())
            .AddHttpMessageHandler(() => new ResponseSizeLimit(ReplayHttp.MaxResponseBytes));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IReplayClient, OpenAiReplayClient>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IReplayClient, AnthropicReplayClient>());
        return services;
    }
}
