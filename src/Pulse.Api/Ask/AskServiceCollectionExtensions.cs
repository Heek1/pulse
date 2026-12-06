using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Pulse.Api.Ask;

/// <summary>Registers Ask Pulse's model-backed reader (docs/decisions/0029).</summary>
internal static class AskServiceCollectionExtensions
{
    public static IServiceCollection AddPulseAsk(this IServiceCollection services)
    {
        services.AddOptions<AskOptions>()
            .BindConfiguration(AskOptions.Section)
            .ValidateDataAnnotations()
            .Validate(
                options => AskOptions.Efforts.Contains(options.Effort, StringComparer.Ordinal),
                $"Pulse:Ask:Effort must be one of {string.Join(", ", AskOptions.Efforts)}.")
            .ValidateOnStart();

        services.AddHttpClient(ClaudeAskReader.HttpClientName);
        services.TryAddSingleton<IAskReader, ClaudeAskReader>();
        return services;
    }
}
