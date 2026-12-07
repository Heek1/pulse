using System.Diagnostics;
using System.Reflection;

namespace Pulse.Hosting.Telemetry;

/// <summary>
/// Names Pulse uses for its own telemetry (docs/decisions/0034): the activity
/// source and meter its code records to, and the user agent its own exporter
/// sends with.
/// </summary>
public static class PulseTelemetry
{
    /// <summary>The <see cref="ActivitySource"/> and <c>Meter</c> name for Pulse's own spans and instruments.</summary>
    public const string Name = "Pulse";

    /// <summary>
    /// Prepended to the OTLP exporter's user agent. Requests that carry it are
    /// Pulse exporting its own spans; they are not traced, so a Pulse that sends
    /// its telemetry to itself does not trace its own exports for ever.
    /// </summary>
    public const string ExporterUserAgent = "Pulse-Self-Telemetry";

    /// <summary>The version every Pulse process reports: the informational version of this assembly.</summary>
    public static readonly string Version =
        typeof(PulseTelemetry).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";

    /// <summary>Spans Pulse records around its own work: worker rounds and the Ask Pulse model call.</summary>
    public static readonly ActivitySource Source = new(Name, Version);
}
