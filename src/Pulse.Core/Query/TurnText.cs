using System.Text.Json;
using Pulse.Core.Ingest;
using Pulse.Core.Replay;

namespace Pulse.Core.Query;

/// <summary>
/// The words of one turn of a session, read from what its trace recorded
/// (docs/decisions/0049): what was asked, and what was answered. Apps record content
/// in many shapes, so anything that holds no plain text reads as <see langword="null"/>.
/// </summary>
public static class TurnText
{
    /// <summary>The most characters of a turn's text; the trace has the rest.</summary>
    public const int MaxLength = 2_000;

    private static readonly string[] Conversations = ["messages", "input", "contents"];

    /// <summary>
    /// The user's words in a recorded input: a string, the last user message of a
    /// conversation, or the only text value of an object, which is what a function
    /// with one text argument records.
    /// </summary>
    public static string? Asked(JsonElement? input) => input is { } value ? Shorten(AskedIn(value)) : null;

    /// <summary>The text of a recorded output: a string or an assistant message.</summary>
    public static string? Answered(JsonElement? output) => Shorten(ReplayPrompts.OutputText(output));

    private static string? AskedIn(JsonElement input)
    {
        switch (input.ValueKind)
        {
            case JsonValueKind.String:
                return input.GetString();
            case JsonValueKind.Array:
                return LastUserMessage(input);
            case JsonValueKind.Object:
                break;
            default:
                return null;
        }

        if (input.TryGetProperty(SpanBatchValidator.TruncatedMarker, out _))
        {
            return null;
        }

        foreach (var name in Conversations)
        {
            if (input.TryGetProperty(name, out var conversation) && conversation.ValueKind is JsonValueKind.String or JsonValueKind.Array)
            {
                return AskedIn(conversation);
            }
        }

        if (IsUserMessage(input))
        {
            return ReplayPrompts.OutputText(input);
        }

        using var properties = input.EnumerateObject();
        return properties.MoveNext() && properties.Current.Value is { ValueKind: JsonValueKind.String } only && !properties.MoveNext()
            ? only.GetString()
            : null;
    }

    /// <summary>The last user message that holds text: a turn of tool results alone is not one.</summary>
    private static string? LastUserMessage(JsonElement messages)
    {
        for (var i = messages.GetArrayLength() - 1; i >= 0; i--)
        {
            var message = messages[i];
            var text = message.ValueKind switch
            {
                JsonValueKind.String => message.GetString(),
                JsonValueKind.Object when IsUserMessage(message) => ReplayPrompts.OutputText(message),
                _ => null,
            };
            if (!string.IsNullOrWhiteSpace(text))
            {
                return text;
            }
        }

        return null;
    }

    /// <summary>A message from the user. Gemini contents may leave the role out.</summary>
    private static bool IsUserMessage(JsonElement message) =>
        message.TryGetProperty("role", out var role)
            ? role.ValueKind == JsonValueKind.String && role.ValueEquals(ReplayMessage.User)
            : message.TryGetProperty("parts", out _);

    private static string? Shorten(string? text)
    {
        text = text?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        if (text.Length <= MaxLength)
        {
            return text;
        }

        // Don't leave half of a surrogate pair before the ellipsis.
        var end = char.IsHighSurrogate(text[MaxLength - 2]) ? MaxLength - 2 : MaxLength - 1;
        return string.Concat(text.AsSpan(0, end), "…");
    }
}
