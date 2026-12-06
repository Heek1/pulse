using System.ComponentModel.DataAnnotations;

namespace Pulse.Api.Ask;

/// <summary>
/// <c>Pulse:Ask</c>: the model that reads Ask Pulse questions (docs/decisions/0029).
/// Without a key the dashboard reads questions with its own rules, as it always has.
/// </summary>
public sealed class AskOptions
{
    public const string Section = "Pulse:Ask";

    /// <summary>The efforts the Messages API accepts.</summary>
    public static IReadOnlyList<string> Efforts { get; } = ["low", "medium", "high", "xhigh", "max"];

    /// <summary>An Anthropic API key. Empty turns the model off.</summary>
    public string? AnthropicApiKey { get; set; }

    /// <summary>The Claude model that reads questions.</summary>
    [Required]
    public string Model { get; set; } = "claude-opus-5-5";

    /// <summary>How hard the model thinks: a question is a small task, so low by default.</summary>
    public string Effort { get; set; } = "low";

    /// <summary>
    /// Whether a question the model declines is sent on to the API's default
    /// fallback model within the same request.
    /// </summary>
    public bool RefusalFallback { get; set; } = true;

    /// <summary>Questions each user may ask a minute.</summary>
    [Range(1, 10_000)]
    public int QuestionsPerMinute { get; set; } = 10;

    /// <summary>Questions all users together may ask a minute, so one key is not run up by many accounts.</summary>
    [Range(1, 100_000)]
    public int InstanceQuestionsPerMinute { get; set; } = 120;

    /// <summary>How long a question may take before the dashboard reads it with its own rules instead.</summary>
    [Range(1, 300)]
    public int TimeoutSeconds { get; set; } = 30;

    public bool Enabled => !string.IsNullOrWhiteSpace(AnthropicApiKey);
}
