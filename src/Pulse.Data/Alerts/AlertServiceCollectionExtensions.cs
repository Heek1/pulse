using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Pulse.Core.Alerts;

namespace Pulse.Data.Alerts;

/// <summary>Registers alert evaluation and webhook delivery (docs/decisions/0028).</summary>
public static class AlertServiceCollectionExtensions
{
    /// <summary>
    /// Adds the shared data-protection key ring (webhook secrets are encrypted
    /// with it), the address policy from <c>Pulse:Alerts:AllowedNetworks</c>,
    /// the fenced webhook sender, the evaluator and the outbox.
    /// </summary>
    public static IServiceCollection AddPulseAlerts(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddPulseDataProtection();
        services.AddOptions<AlertOptions>()
            .BindConfiguration(AlertOptions.Section)
            .Validate(
                static options => NetworksProblem(options.AllowedNetworks) is null,
                "Pulse:Alerts:AllowedNetworks must be a list of CIDR networks, such as 10.20.0.0/16.")
            .ValidateOnStart();

        services.TryAddSingleton(static serviceProvider =>
            WebhookAddressPolicy.FromNetworks(serviceProvider.GetRequiredService<IOptions<AlertOptions>>().Value.AllowedNetworks));
        services.TryAddSingleton<AlertSecrets>();
        services.TryAddSingleton<WebhookSender>();
        services.TryAddSingleton<AlertEvaluator>();
        services.TryAddSingleton<WebhookDeliveries>();
        return services;
    }

    internal static string? NetworksProblem(IEnumerable<string>? networks)
    {
        try
        {
            WebhookAddressPolicy.FromNetworks(networks);
            return null;
        }
        catch (FormatException exception)
        {
            return exception.Message;
        }
    }
}
