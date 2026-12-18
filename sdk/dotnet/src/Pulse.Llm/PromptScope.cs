using System.Globalization;

namespace Pulse.Llm;

/// <summary>A prompt's name and, when given, its version.</summary>
internal sealed record PromptRef(string Name, string? Version)
{
    public const string NameAttribute = "gen_ai.prompt.name";
    public const string VersionAttribute = "gen_ai.prompt.version";
    public const int MaxNameLength = 128;
    public const int MaxVersionLength = 64;

    /// <summary>
    /// The prompt a block records, or <see langword="null"/> when the name is unusable. A
    /// version that is not a short label is left out. Neither throws: a bad label must
    /// not break the application, and the server ignores it anyway (docs/decisions/0048).
    /// </summary>
    public static PromptRef? Make(string? name, string? version)
    {
        if (Label(name, MaxNameLength) is not { } kept)
        {
            Log.Warn($"a prompt name must be text of 1 to {MaxNameLength} characters without control characters; calls in this block record no prompt");
            return null;
        }

        if (version is null)
        {
            return new PromptRef(kept, null);
        }

        var keptVersion = Label(version, MaxVersionLength);
        if (keptVersion is null)
        {
            Log.Warn($"a prompt version must be text of 1 to {MaxVersionLength} characters or a whole number; prompt \"{kept}\" records none");
        }

        return new PromptRef(kept, keptVersion);
    }

    /// <summary>A whole-number version, sent as its digits.</summary>
    public static PromptRef? Make(string? name, long version) =>
        version >= 0 ? Make(name, version.ToString(CultureInfo.InvariantCulture)) : Make(name, string.Empty);

    private static string? Label(string? value, int maxLength)
    {
        var text = value?.Trim();
        return text is { Length: > 0 } && text.Length <= maxLength && !text.Any(char.IsControl) ? text : null;
    }
}

/// <summary>
/// The prompt of the code that is running, across <c>await</c>, as a <c>using</c> block
/// sets it. Disposing the block makes the enclosing block's prompt current again.
/// </summary>
internal sealed class PromptScope : IDisposable
{
    private static readonly AsyncLocal<PromptRef?> Active = new();

    private readonly PromptRef? _prompt;
    private readonly PromptRef? _outer;

    private PromptScope(PromptRef? prompt)
    {
        _prompt = prompt;
        _outer = Active.Value;
        // A block whose name was unusable leaves the enclosing block's prompt in place.
        if (prompt is not null)
        {
            Active.Value = prompt;
        }
    }

    /// <summary>The prompt of the innermost block around the running code, if any.</summary>
    public static PromptRef? Current => Active.Value;

    /// <summary>Enters a block; a synchronous call, so the caller keeps the new context.</summary>
    public static PromptScope Enter(PromptRef? prompt) => new(prompt);

    public void Dispose()
    {
        if (_prompt is not null && ReferenceEquals(Active.Value, _prompt))
        {
            Active.Value = _outer;
        }
    }
}
