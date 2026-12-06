namespace Pulse.Data.Alerts;

/// <summary>Alert settings (<c>Pulse:Alerts</c>).</summary>
public sealed class AlertOptions
{
    public const string Section = "Pulse:Alerts";

    /// <summary>
    /// Networks webhooks may reach even though they are private, local or
    /// reserved, in CIDR notation (for example <c>10.20.0.0/16</c> for a receiver
    /// inside your own network). Empty by default: public addresses only.
    /// </summary>
    public List<string> AllowedNetworks { get; set; } = [];
}
