using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Pulse.Core.Replay;

/// <summary>A turn of a replayed conversation: <c>user</c> or <c>assistant</c>, and its text.</summary>
public sealed record ReplayMessage(string Role, string Text)
{
    public const string User = "user";
    public const string Assistant = "assistant";
}

/// <summary>What Replay sends: system instructions, if any, and the conversation, ending with a user turn.</summary>
public sealed record ReplayPrompt(string? System, IReadOnlyList<ReplayMessage> Messages)
{
    /// <summary>Characters of text in the prompt, system instructions included.</summary>
    public int Length => (System?.Length ?? 0) + Messages.Sum(m => m.Text.Length);
}

/// <summary>A recorded prompt read for Replay: the prompt, or why it cannot be replayed.</summary>
public sealed record ReplayPromptReading(ReplayPrompt? Prompt, string? Problem);

/// <summary>
/// Reads the prompt a span recorded into a conversation Replay can send to any
/// provider (docs/decisions/0035). It understands the shapes the SDKs and
/// OpenTelemetry's GenAI conventions store: OpenAI chat messages and Responses
/// input, Anthropic Messages, Gemini contents and <c>gen_ai.input.messages</c>.
/// Only text is carried over; images, files, audio and tool calls are refused,
/// since a text-only copy would not be the same call.
/// </summary>
public static class ReplayPrompts
{
    public const int MaxMessages = 200;
    public const int MaxLength = 200_000;

    public const string NoPrompt = "This span has no recorded prompt: content capture was off, or it is not a model call.";
    public const string Truncated = "This span's prompt was larger than 32 KiB and was stored cut short, so it cannot be sent again as it was.";
    public const string Unrecognized = "This span's prompt is not in a shape Replay knows: OpenAI or Anthropic messages, Gemini contents, or OpenTelemetry GenAI messages.";
    public const string Media = "This span's prompt has images, files or audio; Replay sends text conversations only.";
    public const string Tools = "This span's prompt has tool calls or tool results; Replay sends text conversations only.";
    public const string NoUserTurn = "The conversation must end with a user turn for a model to answer it.";

    public static readonly string TooLong =
        string.Create(CultureInfo.InvariantCulture, $"Replay sends at most {MaxMessages} turns and {MaxLength:N0} characters.");

    private static readonly HashSet<string> TextTypes = new(StringComparer.Ordinal) { "text", "input_text", "output_text" };

    private static readonly HashSet<string> SkippedTypes = new(StringComparer.Ordinal) { "thinking", "redacted_thinking", "reasoning" };

    private static readonly HashSet<string> ToolTypes = new(StringComparer.Ordinal)
    {
        "tool_use", "tool_result", "tool_call", "tool_call_response", "function_call", "function_call_output",
        "function_response", "server_tool_use", "web_search_tool_result", "mcp_tool_use", "mcp_tool_result",
    };

    private static readonly HashSet<string> ToolKeys = new(StringComparer.Ordinal)
    {
        "tool_calls", "function_call", "tool_call_id", "functionCall", "functionResponse",
    };

    /// <summary>The span's recorded input as a conversation, or why it cannot be replayed.</summary>
    public static ReplayPromptReading Read(JsonElement? input)
    {
        if (input is not { } value || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return Fail(NoPrompt);
        }

        var reader = new Reader();
        var read = value.ValueKind switch
        {
            JsonValueKind.String => reader.Turn(ReplayMessage.User, value),
            JsonValueKind.Array => reader.Turns(value),
            JsonValueKind.Object => reader.Root(value),
            _ => Unrecognized,
        };
        return read is null ? Validate(reader.ToPrompt()) : Fail(read);
    }

    /// <summary>Checks a prompt's size and that it ends with a user turn.</summary>
    public static ReplayPromptReading Validate(ReplayPrompt prompt)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        if (prompt.Messages.Count == 0 || prompt.Messages[^1].Role != ReplayMessage.User)
        {
            return Fail(prompt.Messages.Count == 0 && prompt.System is null ? NoPrompt : NoUserTurn);
        }

        return prompt.Messages.Count > MaxMessages || prompt.Length > MaxLength
            ? Fail(TooLong)
            : new ReplayPromptReading(prompt, null);
    }

    /// <summary>
    /// The text of a recorded output: a string, an assistant message (OpenAI,
    /// Anthropic or GenAI parts), or the first of several. <see langword="null"/>
    /// when there is none or it holds no text.
    /// </summary>
    public static string? OutputText(JsonElement? output)
    {
        if (output is not { } value)
        {
            return null;
        }

        switch (value.ValueKind)
        {
            case JsonValueKind.String:
                return value.GetString();
            case JsonValueKind.Array:
                return value.GetArrayLength() > 0 ? OutputText(value[0]) : null;
            case JsonValueKind.Object:
                if (value.TryGetProperty("pulseTruncated", out _))
                {
                    return null;
                }

                foreach (var name in (ReadOnlySpan<string>)["content", "parts", "text", "output"])
                {
                    if (value.TryGetProperty(name, out var inner))
                    {
                        return inner.ValueKind == JsonValueKind.Array ? JoinText(inner) : OutputText(inner);
                    }
                }

                return null;
            default:
                return null;
        }
    }

    private static string? JoinText(JsonElement parts)
    {
        var text = new StringBuilder();
        foreach (var part in parts.EnumerateArray())
        {
            var piece = part.ValueKind == JsonValueKind.String ? part.GetString() : PartText(part);
            if (!string.IsNullOrEmpty(piece))
            {
                text.Append(text.Length > 0 ? "\n" : string.Empty).Append(piece);
            }
        }

        return text.Length > 0 ? text.ToString() : null;
    }

    private static string? PartText(JsonElement part)
    {
        if (part.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var type = part.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
        if (type is not null && !TextTypes.Contains(type))
        {
            return null;
        }

        foreach (var name in (ReadOnlySpan<string>)["text", "content"])
        {
            if (part.TryGetProperty(name, out var text) && text.ValueKind == JsonValueKind.String)
            {
                return text.GetString();
            }
        }

        return null;
    }

    private static ReplayPromptReading Fail(string problem) => new(null, problem);

    /// <summary>Collects system text and turns; each method returns a problem, or <see langword="null"/>.</summary>
    private sealed class Reader
    {
        private readonly StringBuilder _system = new();
        private readonly List<ReplayMessage> _messages = [];

        public ReplayPrompt ToPrompt() => new(_system.Length > 0 ? _system.ToString() : null, _messages);

        public string? Root(JsonElement root)
        {
            if (root.TryGetProperty("pulseTruncated", out _))
            {
                return Truncated;
            }

            foreach (var name in (ReadOnlySpan<string>)["system", "system_instructions", "system_instruction", "instructions"])
            {
                if (root.TryGetProperty(name, out var system) && System(system) is { } problem)
                {
                    return problem;
                }
            }

            foreach (var name in (ReadOnlySpan<string>)["messages", "input", "contents"])
            {
                if (root.TryGetProperty(name, out var turns))
                {
                    return turns.ValueKind switch
                    {
                        JsonValueKind.String => Turn(ReplayMessage.User, turns),
                        JsonValueKind.Array => Turns(turns),
                        _ => Unrecognized,
                    };
                }
            }

            return Unrecognized;
        }

        public string? Turns(JsonElement turns)
        {
            foreach (var turn in turns.EnumerateArray())
            {
                if (turn.ValueKind != JsonValueKind.Object)
                {
                    return Unrecognized;
                }

                if (Message(turn) is { } problem)
                {
                    return problem;
                }
            }

            return null;
        }

        public string? Turn(string role, JsonElement content)
        {
            var text = new StringBuilder();
            if (Content(content, text) is { } problem)
            {
                return problem;
            }

            if (text.Length > 0)
            {
                _messages.Add(new ReplayMessage(role, text.ToString()));
            }

            return null;
        }

        private string? Message(JsonElement message)
        {
            foreach (var key in ToolKeys)
            {
                if (message.TryGetProperty(key, out var value) && value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)
                    && !(value.ValueKind == JsonValueKind.Array && value.GetArrayLength() == 0))
                {
                    return Tools;
                }
            }

            if (message.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String
                && ToolTypes.Contains(type.GetString()!))
            {
                return Tools;
            }

            var role = message.TryGetProperty("role", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null;
            var content = message.TryGetProperty("content", out var c) ? c : message.TryGetProperty("parts", out var p) ? p : default;
            return role switch
            {
                "system" or "developer" => System(content),
                "user" => Turn(ReplayMessage.User, content),
                "assistant" or "model" => Turn(ReplayMessage.Assistant, content),
                "tool" or "function" or "ipython" => Tools,
                _ => Unrecognized,
            };
        }

        private string? System(JsonElement value)
        {
            if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            {
                return null;
            }

            // Gemini's system_instruction is a content object with parts.
            if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty("parts", out var parts))
            {
                value = parts;
            }

            var text = new StringBuilder();
            if (Content(value, text) is { } problem)
            {
                return problem;
            }

            if (text.Length > 0)
            {
                _system.Append(_system.Length > 0 ? "\n\n" : string.Empty).Append(text);
            }

            return null;
        }

        /// <summary>Appends a message's text: a string, or text parts; any other part is a problem.</summary>
        private static string? Content(JsonElement content, StringBuilder text)
        {
            switch (content.ValueKind)
            {
                case JsonValueKind.Undefined or JsonValueKind.Null:
                    return null;
                case JsonValueKind.String:
                    text.Append(content.GetString());
                    return null;
                case JsonValueKind.Array:
                    foreach (var part in content.EnumerateArray())
                    {
                        if (Part(part, text) is { } problem)
                        {
                            return problem;
                        }
                    }

                    return null;
                case JsonValueKind.Object:
                    return Part(content, text);
                default:
                    return Unrecognized;
            }
        }

        private static string? Part(JsonElement part, StringBuilder text)
        {
            string? piece;
            if (part.ValueKind == JsonValueKind.String)
            {
                piece = part.GetString();
            }
            else if (part.ValueKind != JsonValueKind.Object)
            {
                return Unrecognized;
            }
            else
            {
                var type = part.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
                if (type is not null && SkippedTypes.Contains(type))
                {
                    return null;
                }

                if ((type is not null && ToolTypes.Contains(type)) || ToolKeys.Any(key => part.TryGetProperty(key, out _)))
                {
                    return Tools;
                }

                if (type is not null && !TextTypes.Contains(type))
                {
                    return Media;
                }

                piece = PartText(part);
                if (piece is null)
                {
                    // A Gemini part without text holds inline data or a file.
                    return part.TryGetProperty("inline_data", out _) || part.TryGetProperty("inlineData", out _)
                        || part.TryGetProperty("file_data", out _) || part.TryGetProperty("fileData", out _)
                        ? Media
                        : Unrecognized;
                }
            }

            if (!string.IsNullOrEmpty(piece))
            {
                text.Append(text.Length > 0 ? "\n" : string.Empty).Append(piece);
            }

            return null;
        }
    }
}
