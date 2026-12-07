using Microsoft.Extensions.DependencyInjection.Extensions;
using Pulse.Data;
using Pulse.Data.Replay;

namespace Pulse.Api.Replay;

/// <summary>Registers Replay and the projects' provider keys (docs/decisions/0035).</summary>
internal static class ReplayServiceCollectionExtensions
{
    public static IServiceCollection AddPulseReplay(this IServiceCollection services)
    {
        services.AddOptions<ReplayOptions>()
            .BindConfiguration(ReplayOptions.Section)
            .ValidateDataAnnotations()
            .ValidateOnStart();

        services.AddPulseDataProtection();
        services.TryAddSingleton<ProviderKeyVault>();

        // Every replay leaves through the fence: public addresses only, no proxy or
        // redirects, at most 1 MiB read back.
        services.AddHttpClient(ReplayHttp.ClientName)
            .ConfigurePrimaryHttpMessageHandler(() => ReplayHttp.CreateHandler())
            .AddHttpMessageHandler(() => new ResponseSizeLimit(ReplayHttp.MaxResponseBytes));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IReplayClient, OpenAiReplayClient>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IReplayClient, AnthropicReplayClient>());
        return services;
    }
}
