using System.Globalization;
using System.Text.Json;

namespace Pulse.Core.Prompts;

/// <summary>
/// The prompt a model call ran with: the template's name and, when the app gave
/// one, its version (docs/decisions/0048). Both are labels from the app's code.
/// </summary>
/// <param name="Name">The prompt's name, trimmed.</param>
/// <param name="Version">Its version, trimmed; null when the app gave none.</param>
public sealed record PromptRef(string Name, string? Version)
{
    /// <summary>The prompt's name (OpenTelemetry GenAI semantic conventions).</summary>
    public const string NameAttribute = "gen_ai.prompt.name";

    /// <summary>The prompt's version (OpenTelemetry GenAI semantic conventions).</summary>
    public const string VersionAttribute = "gen_ai.prompt.version";

    /// <summary>The longest name kept, in characters.</summary>
    public const int MaxNameLength = 128;

    /// <summary>The longest version kept, in characters.</summary>
    public const int MaxVersionLength = 64;

    /// <summary>
    /// Reads the prompt from a span's attributes. Without a usable name there is no
    /// prompt. A version that is neither a short label nor a whole number is
    /// ignored, and the prompt has no version. Nothing here rejects the span.
    /// </summary>
    public static PromptRef? From(JsonElement? attributes)
    {
        if (attributes is not { ValueKind: JsonValueKind.Object } values
            || !values.TryGetProperty(NameAttribute, out var nameValue)
            || Label(nameValue, MaxNameLength) is not { } name)
        {
            return null;
        }

        var version = values.TryGetProperty(VersionAttribute, out var versionValue)
            ? Label(versionValue, MaxVersionLength) ?? WholeNumber(versionValue)
            : null;
        return new PromptRef(name, version);
    }

    private static string? Label(JsonElement value, int maxLength)
    {
        if (value.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var text = value.GetString()!.Trim();
        return text.Length is > 0 && text.Length <= maxLength && !text.Any(char.IsControl) ? text : null;
    }

    private static string? WholeNumber(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) && number >= 0
            ? number.ToString(CultureInfo.InvariantCulture)
            : null;
}
