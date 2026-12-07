using System.Globalization;

namespace Pulse.Core.Replay;

/// <summary>The providers Replay can call, by the names the price catalog uses (docs/decisions/0035).</summary>
public static class ReplayProviders
{
    public const string OpenAi = "openai";
    public const string Anthropic = "anthropic";

    public static IReadOnlyList<string> All { get; } = [OpenAi, Anthropic];

    public static bool IsKnown(string? provider) => provider is OpenAi or Anthropic;
}

/// <summary>What a stored provider key must look like (docs/decisions/0035).</summary>
public static class ProviderKeyRules
{
    public const int MinLength = 20;
    public const int MaxLength = 512;

    /// <summary>How many of a key's last characters the dashboard may show.</summary>
    public const int HintLength = 4;

    /// <summary>
    /// What is wrong with a key, or <see langword="null"/>: 20 to 512 printable
    /// ASCII characters without spaces. Only the shape is checked; the first
    /// replay shows whether the provider accepts it.
    /// </summary>
    public static string? Problem(string? key)
    {
        if (string.IsNullOrEmpty(key))
        {
            return "A key is required.";
        }

        if (key.Length is < MinLength or > MaxLength)
        {
            return string.Create(CultureInfo.InvariantCulture, $"A provider key is {MinLength} to {MaxLength} characters.");
        }

        foreach (var c in key)
        {
            if (c is < '!' or > '~')
            {
                return "Paste the key alone: printable characters, no spaces or line breaks.";
            }
        }

        return null;
    }

    /// <summary>The key's last characters, enough to tell two keys apart.</summary>
    public static string Hint(string key)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        return key.Length <= HintLength ? key : key[^HintLength..];
    }
}
