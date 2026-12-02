namespace Pulse.Core.Diagnostics;

/// <summary>Tags that decide which probe runs a health check.</summary>
public static class HealthTags
{
    /// <summary>
    /// Checks that must pass before an instance receives traffic (<c>/readyz</c>).
    /// Liveness (<c>/healthz</c>) runs no dependency checks, so a database outage
    /// never makes an orchestrator restart processes that are themselves fine.
    /// </summary>
    public const string Ready = "ready";
}
