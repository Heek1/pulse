namespace Pulse.Llm;

/// <summary>What Budget Guard does while Pulse cannot be reached (<c>PULSE_GUARD_ON_ERROR</c>).</summary>
public enum GuardFailureMode
{
    /// <summary>Calls run as asked, so Pulse being down never takes the application with it. The default.</summary>
    Open,

    /// <summary>
    /// An unreachable Pulse counts as a used-up budget: the last policy seen is applied,
    /// or calls are blocked if none was seen.
    /// </summary>
    Closed,
}
