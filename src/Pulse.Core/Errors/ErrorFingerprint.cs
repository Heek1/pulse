using System.Security.Cryptography;
using System.Text;
using Pulse.Core.Ingest;

namespace Pulse.Core.Errors;

/// <summary>
/// Tells whether two failed spans failed the same way (docs/decisions/0055): the
/// same step, and the same message once the parts that differ from one failure to
/// the next, such as ids, amounts and addresses, are taken out.
/// </summary>
public static class ErrorFingerprint
{
    /// <summary>Longer messages are compared by their start.</summary>
    private const int MaxPatternLength = 300;

    /// <summary>A mix of letters and digits this long is an id, not a name.</summary>
    private const int IdLength = 8;

    /// <summary>What stands in for a part that varies.</summary>
    private const char Varies = '#';

    /// <summary>What a number followed by one of these counts; without one, 429 or 503 is a status code and stays.</summary>
    private static readonly HashSet<string> Units = new(StringComparer.Ordinal)
    {
        "ms", "s", "sec", "secs", "second", "seconds", "min", "mins", "minute", "minutes", "hour", "hours", "day", "days",
        "millisecond", "milliseconds", "token", "tokens", "byte", "bytes", "kb", "mb", "gb", "char", "chars", "character", "characters",
        "item", "items", "row", "rows", "message", "messages", "request", "requests",
    };

    /// <summary>The fingerprint of a failure, the same on every machine and in every version that reads messages the same way.</summary>
    public static Guid Of(SpanKind kind, string name, string? message)
    {
        ArgumentNullException.ThrowIfNull(name);
        var text = $"{SpanWireNames.Format(kind)}\n{Pattern(name)}\n{Pattern(message)}";
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(Encoding.UTF8.GetBytes(text), hash);
        return new Guid(hash[..16], bigEndian: true);
    }

    /// <summary>
    /// The first line of a message in lower case, with <c>#</c> for what varies.
    /// It reads the text once, so a message made to be slow is not.
    /// </summary>
    public static string Pattern(string? message)
    {
        var line = FirstLine(message);
        var pattern = new StringBuilder(Math.Min(line.Length, MaxPatternLength));
        var at = 0;
        while (at < line.Length && pattern.Length < MaxPatternLength)
        {
            var c = line[at];
            if (char.IsAsciiLetterOrDigit(c))
            {
                var end = WordEnd(line, at);
                AppendWord(pattern, line[at..end], NextWord(line, end));
                at = end;
            }
            else if (c == '<' && MaskedEnd(line, at) is { } masked)
            {
                // A value Privacy Shield masked, such as <email:kfbnoaedlh>: which one it was varies.
                pattern.Append(line[at..line.IndexOf(':', at)].ToLowerInvariant()).Append('>');
                at = masked;
            }
            else
            {
                if (!char.IsWhiteSpace(c))
                {
                    pattern.Append(char.ToLowerInvariant(c));
                }
                else if (pattern.Length > 0 && pattern[^1] != ' ')
                {
                    pattern.Append(' ');
                }

                at++;
            }
        }

        return pattern.ToString(0, Math.Min(pattern.Length, MaxPatternLength)).TrimEnd();
    }

    private static string FirstLine(string? message)
    {
        foreach (var line in (message ?? "").AsSpan().EnumerateLines())
        {
            var trimmed = line.Trim();
            if (!trimmed.IsEmpty)
            {
                return trimmed.ToString();
            }
        }

        return "";
    }

    /// <summary>The end of a word: letters and digits, joined by single <c>-</c>, <c>_</c> or <c>.</c>.</summary>
    private static int WordEnd(string line, int start)
    {
        var end = start + 1;
        while (end < line.Length
            && (char.IsAsciiLetterOrDigit(line[end])
                || (line[end] is '-' or '_' or '.' && end + 1 < line.Length && char.IsAsciiLetterOrDigit(line[end + 1]))))
        {
            end++;
        }

        return end;
    }

    /// <summary>The word after a single space, or none.</summary>
    private static string NextWord(string line, int end) =>
        end + 1 < line.Length && line[end] == ' ' && char.IsAsciiLetterOrDigit(line[end + 1])
            ? line[(end + 1)..WordEnd(line, end + 1)].ToLowerInvariant()
            : "";

    /// <summary>The end of a Privacy Shield placeholder that starts here, or <c>null</c>.</summary>
    private static int? MaskedEnd(string line, int start)
    {
        const int Letters = 10;
        var colon = start + 1;
        while (colon < line.Length && (char.IsAsciiLetterOrDigit(line[colon]) || line[colon] is '_' or '-'))
        {
            colon++;
        }

        var close = colon + 1 + Letters;
        return colon > start + 1 && close < line.Length && line[colon] == ':' && line[close] == '>'
            && line.AsSpan(colon + 1, Letters).IndexOfAnyExceptInRange('a', 'p') < 0
            ? close + 1
            : null;
    }

    private static void AppendWord(StringBuilder pattern, string original, string next)
    {
        var word = original.ToLowerInvariant();
        if (!word.Any(char.IsAsciiDigit))
        {
            pattern.Append(word);
            return;
        }

        var parts = word.Split('-', '_', '.');
        if (parts.Length == 1)
        {
            AppendPart(pattern, word, next);
        }
        else if (parts[0].All(char.IsAsciiDigit) || Guid.TryParse(word, out _))
        {
            AppendVarying(pattern); // 30.5, 10.0.0.12, 2026-12-28 or a UUID
        }
        else
        {
            // A name with numbers in it, such as gpt-4.1 or order-88213: short ones name a version, longer ones a thing.
            var at = 0;
            foreach (var part in parts)
            {
                if (at > 0)
                {
                    pattern.Append(word[at - 1]);
                }

                var varies = part.Any(char.IsAsciiDigit) && (part.All(char.IsAsciiDigit) ? part.Length > 2 : part.Length >= IdLength);
                pattern.Append(varies ? Varies.ToString() : part);
                at += part.Length + 1;
            }
        }
    }

    /// <summary>A word of one part that has a digit in it.</summary>
    private static void AppendPart(StringBuilder pattern, string word, string next)
    {
        if (word.All(char.IsAsciiDigit))
        {
            if (word.Length == 3 && word[0] is '4' or '5' && !Units.Contains(next))
            {
                pattern.Append(word); // an HTTP status
            }
            else
            {
                AppendVarying(pattern);
            }
        }
        else if (word.Length >= IdLength)
        {
            AppendVarying(pattern);
        }
        else if (char.IsAsciiDigit(word[0]))
        {
            AppendVarying(pattern); // 30s or 12kb: the unit stays
            pattern.Append(word.AsSpan().TrimStart("0123456789"));
        }
        else
        {
            pattern.Append(word); // utf8, gpt4
        }
    }

    /// <summary>Adds the mark of a varying part, once for a list of them: "1, 2, 3" reads as "1, 2" does.</summary>
    private static void AppendVarying(StringBuilder pattern)
    {
        if (pattern.Length >= 3 && pattern[^1] == ' ' && pattern[^2] == ',' && pattern[^3] == Varies)
        {
            pattern.Length -= 2;
        }
        else if (pattern.Length >= 2 && pattern[^1] == ',' && pattern[^2] == Varies)
        {
            pattern.Length--;
        }
        else
        {
            pattern.Append(Varies);
        }
    }
}
