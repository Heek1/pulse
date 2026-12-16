namespace Pulse.Llm;

/// <summary>The SDK's own messages. A logger that fails never takes the application with it.</summary>
internal static class Log
{
    private static IPulseLogger _current = new StandardErrorLogger();

    /// <summary>Sends the SDK's messages to <paramref name="logger"/>; <see langword="null"/> restores standard error.</summary>
    public static void Use(IPulseLogger? logger) => Volatile.Write(ref _current, logger ?? new StandardErrorLogger());

    public static void Warn(string message, Exception? error = null)
    {
        try
        {
            Volatile.Read(ref _current).Warn($"pulse: {message}{(error is null ? "" : $" ({Describe(error)})")}");
        }
        catch (Exception failure) when (failure is not OutOfMemoryException)
        {
            // A logger that fails must not take the application with it.
        }
    }

    public static void Debug(string message)
    {
        try
        {
            Volatile.Read(ref _current).Debug($"pulse: {message}");
        }
        catch (Exception failure) when (failure is not OutOfMemoryException)
        {
            // As above.
        }
    }

    /// <summary>An exception as "Type: message", the way the other SDKs show errors.</summary>
    public static string Describe(Exception error) => $"{error.GetType().Name}: {error.Message}";

    private sealed class StandardErrorLogger : IPulseLogger
    {
        private readonly bool _debug = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("PULSE_DEBUG"));

        public void Warn(string message) => Console.Error.WriteLine(message);

        public void Debug(string message)
        {
            if (_debug)
            {
                Console.Error.WriteLine(message);
            }
        }
    }
}
