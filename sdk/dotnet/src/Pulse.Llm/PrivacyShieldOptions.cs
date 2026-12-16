using System.Text.RegularExpressions;

namespace Pulse.Llm;

/// <summary>
/// What Privacy Shield masks. It is on by default with every detector; set
/// <see cref="PulseOptions.Privacy"/> to <see langword="false"/> to turn it off.
/// </summary>
public sealed class PrivacyShieldOptions
{
    /// <summary>The built-in detectors to use; all of them when <see langword="null"/>.</summary>
    public IReadOnlyCollection<PrivacyDetector>? Detect { get; init; }

    /// <summary>
    /// Extra patterns by name, such as <c>["order"] = new Regex(@"ORD-\d{6}")</c>, masked as
    /// <c>&lt;order:…&gt;</c>. Names are lowercase letters, digits or <c>_</c>, at most 32.
    /// </summary>
    public IReadOnlyDictionary<string, Regex>? Patterns { get; init; }

    /// <summary>Applied to every masked string last. If it throws, the string is dropped.</summary>
    public Func<string, string>? Redact { get; init; }
}
