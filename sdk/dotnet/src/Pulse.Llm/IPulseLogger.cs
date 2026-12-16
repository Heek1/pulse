namespace Pulse.Llm;

/// <summary>
/// Where the SDK reports its own problems. Nothing the SDK does throws into the
/// application; what goes wrong is reported here instead.
/// </summary>
public interface IPulseLogger
{
    /// <summary>Something the application's owner should know, such as a rejected API key.</summary>
    /// <param name="message">The warning, starting with <c>pulse:</c>.</param>
    void Warn(string message);

    /// <summary>Details for debugging the SDK itself; ignored unless implemented.</summary>
    /// <param name="message">The detail, starting with <c>pulse:</c>.</param>
    void Debug(string message)
    {
    }
}
