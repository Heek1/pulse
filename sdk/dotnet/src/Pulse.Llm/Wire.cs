using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Pulse.Llm;

/// <summary>What content capture needs from Privacy Shield.</summary>
internal interface IMasker
{
    /// <summary><paramref name="text"/> with every detected value replaced, counted into <paramref name="counts"/>.</summary>
    string Mask(string text, IDictionary<string, object?> counts);

    /// <summary>A copy of <paramref name="value"/> with every string masked (keys are left alone).</summary>
    JsonNode? MaskTree(JsonNode? value, IDictionary<string, object?> counts);
}

/// <summary>
/// Keeping spans inside the ingest contract (docs/api/ingest.md). The API rejects a
/// whole batch when one span breaks a rule, so the SDK enforces the rules itself:
/// one oddly named span or one deeply nested prompt must never cost the other
/// spans in its batch.
/// </summary>
internal static class Wire
{
    /// <summary><c>input</c> and <c>output</c> above this size are replaced by a truncation marker, as the API would.</summary>
    public const int MaxContentBytes = 32 * 1024;

    /// <summary>A request body stays below the API's 1 MiB limit (before and after gzip).</summary>
    public const int MaxBodyBytes = 1_000_000;

    private const int MaxDepth = 20; // the API allows 32 levels for the whole body; a span's content starts at level 4
    private const int PreviewChars = 1024;
    private const int LongestMaskedValue = 9 * 1024; // a PEM private key block, the longest value Privacy Shield detects
    private const int MaxAttributes = 64;
    private const int MaxAttributeBytes = 16 * 1024;
    private const int MaxAttributeText = 1024;
    private const int MaxMetadata = 64;
    private const int MaxMetadataBytes = 8 * 1024;
    private const int MaxTags = 20;
    private const int MaxTagLength = 64;
    private const long MaxTokens = 10_000_000;

    /// <summary>Compact JSON that leaves non-ASCII text as it is, so sizes match what is sent.</summary>
    public static readonly JsonSerializerOptions Compact = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static JsonSerializerOptions? _reflection;

    /// <summary>The first <paramref name="max"/> UTF-16 units of <paramref name="text"/>, never ending in half a surrogate pair.</summary>
    public static string Cut(string text, int max)
    {
        if (text.Length <= max)
        {
            return text;
        }

        var end = char.IsHighSurrogate(text[max - 1]) ? max - 1 : max;
        return text[..end];
    }

    /// <summary><paramref name="text"/> with every unpaired surrogate replaced by U+FFFD, which JSON can carry.</summary>
    public static string WellFormed(string text)
    {
        var first = text.AsSpan().IndexOfAnyInRange('\uD800', '\uDFFF');
        if (first < 0)
        {
            return text;
        }

        var builder = new StringBuilder(text.Length);
        builder.Append(text, 0, first);
        for (var index = first; index < text.Length; index++)
        {
            var character = text[index];
            if (char.IsHighSurrogate(character) && index + 1 < text.Length && char.IsLowSurrogate(text[index + 1]))
            {
                builder.Append(character).Append(text[index + 1]);
                index++;
            }
            else
            {
                builder.Append(char.IsSurrogate(character) ? '�' : character);
            }
        }

        return builder.ToString();
    }

    /// <summary>A free-text field without control characters, cut to <paramref name="max"/>; <see langword="null"/> when empty.</summary>
    public static string? Text(string? value, int max)
    {
        if (value is null)
        {
            return null;
        }

        var text = WellFormed(value);
        if (text.AsSpan().IndexOfAnyInRange('\u0000', '\u001f') >= 0 || text.AsSpan().IndexOfAnyInRange('\u007f', '\u009f') >= 0)
        {
            text = string.Create(text.Length, text, static (span, source) =>
            {
                for (var index = 0; index < source.Length; index++)
                {
                    var character = source[index];
                    span[index] = character <= '\u001f' || character is >= '\u007f' and <= '\u009f' ? ' ' : character;
                }
            });
        }

        var cleaned = Cut(text.Trim(), max);
        return cleaned.Length == 0 ? null : cleaned;
    }

    /// <summary>An identifier of printable ASCII without spaces (provider, model); <see langword="null"/> when empty.</summary>
    public static string? Token(string? value, int max)
    {
        if (value is null)
        {
            return null;
        }

        var trimmed = value.Trim();
        var chars = new char[Math.Min(trimmed.Length, max)];
        for (var index = 0; index < chars.Length; index++)
        {
            var character = trimmed[index];
            chars[index] = character is >= '!' and <= '~' ? character : '-';
        }

        var cleaned = new string(chars).Trim('-');
        return cleaned.Length == 0 ? null : cleaned;
    }

    /// <summary>A token count the API accepts, or <see langword="null"/>.</summary>
    public static long? TokenCount(long? value) => value is >= 0 ? Math.Min(value.Value, MaxTokens) : null;

    /// <summary>At most 64 scalar attributes within 16 KiB; later ones are dropped first.</summary>
    public static List<KeyValuePair<string, object?>>? Attributes(IEnumerable<KeyValuePair<string, object?>> values)
    {
        var kept = new List<KeyValuePair<string, object?>>();
        var size = 2;
        foreach (var (key, raw) in values)
        {
            if (kept.Count == MaxAttributes)
            {
                break;
            }

            var name = Text(key, 128);
            if (name is null)
            {
                continue;
            }

            var value = Scalar(raw);
            var entry = Encoding.UTF8.GetByteCount(new JsonObject { [name] = ScalarNode(value) }.ToJsonString(Compact));
            if (size + entry > MaxAttributeBytes)
            {
                continue;
            }

            kept.Add(new KeyValuePair<string, object?>(name, value));
            size += entry;
        }

        return kept.Count == 0 ? null : kept;
    }

    /// <summary>A scalar attribute value as a JSON node.</summary>
    public static JsonNode? ScalarNode(object? value) => value switch
    {
        null => null,
        bool flag => JsonValue.Create(flag),
        long number => JsonValue.Create(number),
        double number => JsonValue.Create(number),
        _ => JsonValue.Create((string)value),
    };

    /// <summary>Trace metadata: at most 64 JSON-safe properties within 8 KiB; later ones are dropped first.</summary>
    public static JsonObject? Metadata(IEnumerable<KeyValuePair<string, object?>> values)
    {
        var kept = new JsonObject();
        var size = 2;
        foreach (var (key, raw) in values)
        {
            if (kept.Count == MaxMetadata)
            {
                break;
            }

            var name = WellFormed(key);
            if (kept.ContainsKey(name))
            {
                continue;
            }

            var value = ToJson(raw, 4);
            var entry = Encoding.UTF8.GetByteCount(new JsonObject { [name] = value?.DeepClone() }.ToJsonString(Compact));
            if (size + entry > MaxMetadataBytes)
            {
                continue;
            }

            kept[name] = value;
            size += entry;
        }

        return kept.Count == 0 ? null : kept;
    }

    /// <summary>At most 20 distinct tags of 1-64 characters.</summary>
    public static List<string>? Tags(IEnumerable<string?> values)
    {
        var kept = new List<string>();
        foreach (var value in values)
        {
            var tag = Text(value, MaxTagLength);
            if (tag is not null && !kept.Contains(tag, StringComparer.Ordinal))
            {
                kept.Add(tag);
                if (kept.Count == MaxTags)
                {
                    break;
                }
            }
        }

        return kept.Count == 0 ? null : kept;
    }

    /// <summary>
    /// A JSON-safe deep copy of <paramref name="value"/>. Copying at capture time means
    /// later changes to the caller's objects (a chat history that keeps growing) never
    /// leak into the span. Strings are made well-formed, cycles become "[Circular]",
    /// binary data its size, and nesting below 20 levels "…". Other objects are copied
    /// through their public properties; where reflection is unavailable (ahead-of-time
    /// compilation), they are recorded as their text.
    /// </summary>
    public static JsonNode? ToJson(object? value, int depth = 0) =>
        Copy(value, depth, new HashSet<object>(ReferenceEqualityComparer.Instance));

    /// <summary>
    /// Captured <c>input</c> or <c>output</c>, already copied by <see cref="ToJson"/>:
    /// masked by Privacy Shield (masked values are counted into <paramref name="counts"/>),
    /// and replaced by a marker with a masked preview when larger than 32 KiB.
    /// </summary>
    public static JsonNode? Content(JsonNode? copy, IMasker? masker, IDictionary<string, object?> counts)
    {
        string encoded;
        try
        {
            encoded = copy is null ? "null" : copy.ToJsonString(Compact);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Log.Debug($"could not capture content ({Log.Describe(error)})");
            return null;
        }

        var size = Encoding.UTF8.GetByteCount(encoded);
        if (size <= MaxContentBytes)
        {
            return masker is null ? copy : masker.MaskTree(copy, counts);
        }

        var preview = Cut(MaskedStart(encoded, PreviewChars, masker, counts), PreviewChars);
        return new JsonObject { ["pulseTruncated"] = true, ["originalBytes"] = size, ["preview"] = preview };
    }

    /// <summary>Adds one to a count kept among a span's attributes.</summary>
    public static void Increment(IDictionary<string, object?> counts, string name) =>
        counts[name] = (counts.TryGetValue(name, out var count) && count is long current ? current : 0) + 1;

    /// <summary>
    /// The start of <paramref name="text"/>, masked: at least its first <paramref name="length"/>
    /// characters, or all of it. Only as much is masked as that needs, however long the text
    /// is. A value cut off at the end of the masked window is not detected, so the window
    /// grows until that unmasked tail lies beyond <paramref name="length"/>, even after
    /// masking has shortened the text in front of it.
    /// </summary>
    public static string MaskedStart(string text, int length, IMasker? masker, IDictionary<string, object?> counts)
    {
        if (masker is null)
        {
            return text;
        }

        for (var window = 16 * 1024; ; window *= 2)
        {
            var scratch = new Dictionary<string, object?>(StringComparer.Ordinal);
            var masked = masker.Mask(Cut(text, window), scratch);
            if (window >= text.Length || masked.Length - LongestMaskedValue >= length)
            {
                foreach (var (name, count) in scratch)
                {
                    counts[name] = (counts.TryGetValue(name, out var current) && current is long known ? known : 0) + (count is long added ? added : 0);
                }

                return masked;
            }
        }
    }

    private static object? Scalar(object? value) => value switch
    {
        null => null,
        bool flag => flag,
        sbyte or byte or short or ushort or int or uint or long => Convert.ToInt64(value, CultureInfo.InvariantCulture),
        ulong number => number <= long.MaxValue ? (long)number : (double)number,
        float or double or decimal => Finite(Convert.ToDouble(value, CultureInfo.InvariantCulture)),
        string text => Cut(WellFormed(text), MaxAttributeText),
        _ => Cut(WellFormed(Convert.ToString(value, CultureInfo.InvariantCulture) ?? ""), MaxAttributeText),
    };

    private static object Finite(double number) =>
        double.IsFinite(number) ? number : number.ToString(CultureInfo.InvariantCulture);

    private static JsonNode? Copy(object? value, int depth, HashSet<object> ancestors)
    {
        switch (value)
        {
            case null:
                return null;
            case string text:
                return JsonValue.Create(WellFormed(text));
            case bool flag:
                return JsonValue.Create(flag);
            case char character:
                return JsonValue.Create(WellFormed(character.ToString()));
            case sbyte or byte or short or ushort or int or uint or long:
                return JsonValue.Create(Convert.ToInt64(value, CultureInfo.InvariantCulture));
            case ulong number:
                return JsonValue.Create(number);
            case float or double:
                var real = Convert.ToDouble(value, CultureInfo.InvariantCulture);
                return double.IsFinite(real) ? JsonValue.Create(real) : JsonValue.Create(real.ToString(CultureInfo.InvariantCulture));
            case decimal number:
                return JsonValue.Create(number);
            case DateTime time:
                return JsonValue.Create(time.ToString("O", CultureInfo.InvariantCulture));
            case DateTimeOffset time:
                return JsonValue.Create(time.ToString("O", CultureInfo.InvariantCulture));
            case DateOnly or TimeOnly or TimeSpan or Guid or Uri or Enum:
                return JsonValue.Create(Convert.ToString(value, CultureInfo.InvariantCulture));
            case byte[] bytes:
                return Bytes(bytes.Length);
            case ReadOnlyMemory<byte> memory:
                return Bytes(memory.Length);
            case Memory<byte> memory:
                return Bytes(memory.Length);
            case ArraySegment<byte> segment:
                return Bytes(segment.Count);
            case Stream:
                return JsonValue.Create("<stream>");
            case JsonNode node:
                return Sanitize(node, depth);
            case JsonElement element:
                return CopyElement(element, depth);
            case JsonDocument document:
                return CopyElement(document.RootElement, depth);
            case Exception error:
                return new JsonObject { ["name"] = error.GetType().Name, ["message"] = WellFormed(error.Message) };
        }

        if (depth >= MaxDepth)
        {
            return JsonValue.Create("…");
        }

        if (!ancestors.Add(value))
        {
            return JsonValue.Create("[Circular]");
        }

        try
        {
            switch (value)
            {
                case IDictionary dictionary:
                    var copy = new JsonObject();
                    foreach (DictionaryEntry entry in dictionary)
                    {
                        copy[WellFormed(Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? "")] = Copy(entry.Value, depth + 1, ancestors);
                    }

                    return copy;
                case IEnumerable items:
                    var array = new JsonArray();
                    foreach (var item in items)
                    {
                        array.Add(Copy(item, depth + 1, ancestors));
                    }

                    return array;
                default:
                    return Reflect(value, depth);
            }
        }
        finally
        {
            ancestors.Remove(value);
        }
    }

    private static JsonValue Bytes(int length) => JsonValue.Create($"<{length} bytes>");

    /// <summary>
    /// A copy of <paramref name="element"/> that no longer depends on its document, cut off
    /// 20 levels below the content's top. Strings with unpaired surrogates, which
    /// <see cref="JsonElement.GetString"/> refuses to read, become well formed instead.
    /// </summary>
    private static JsonNode? CopyElement(JsonElement element, int depth)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                if (depth >= MaxDepth)
                {
                    return JsonValue.Create("…");
                }

                var copy = new JsonObject();
                foreach (var property in element.EnumerateObject())
                {
                    copy[PropertyName(property)] = CopyElement(property.Value, depth + 1);
                }

                return copy;
            case JsonValueKind.Array:
                if (depth >= MaxDepth)
                {
                    return JsonValue.Create("…");
                }

                var array = new JsonArray();
                foreach (var item in element.EnumerateArray())
                {
                    array.Add(CopyElement(item, depth + 1));
                }

                return array;
            case JsonValueKind.String:
                return JsonValue.Create(ElementString(element));
            case JsonValueKind.Number:
                return JsonValue.Create(element.Clone());
            case JsonValueKind.True:
                return JsonValue.Create(true);
            case JsonValueKind.False:
                return JsonValue.Create(false);
            default:
                return null;
        }
    }

    private static string ElementString(JsonElement element)
    {
        try
        {
            return WellFormed(element.GetString() ?? "");
        }
        catch (InvalidOperationException)
        {
            return Unescape(element.GetRawText());
        }
    }

    private static string PropertyName(JsonProperty property)
    {
        try
        {
            return WellFormed(property.Name);
        }
        catch (InvalidOperationException)
        {
            // ToString is the property's raw text, starting at the name's opening quote.
            return Unescape(property.ToString());
        }
    }

    /// <summary>Reads the JSON string literal at the start of <paramref name="raw"/>, turning unpaired surrogates into U+FFFD.</summary>
    internal static string Unescape(string raw)
    {
        var text = new StringBuilder(raw.Length);
        for (var index = raw.IndexOf('"', StringComparison.Ordinal) + 1; index > 0 && index < raw.Length; index++)
        {
            var character = raw[index];
            if (character == '"')
            {
                break;
            }

            if (character != '\\' || index + 1 >= raw.Length)
            {
                text.Append(character);
                continue;
            }

            var escape = raw[++index];
            switch (escape)
            {
                case 'b':
                    text.Append('\b');
                    break;
                case 'f':
                    text.Append('\f');
                    break;
                case 'n':
                    text.Append('\n');
                    break;
                case 'r':
                    text.Append('\r');
                    break;
                case 't':
                    text.Append('\t');
                    break;
                case 'u' when index + 4 < raw.Length && ushort.TryParse(raw.AsSpan(index + 1, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var unit):
                    text.Append((char)unit);
                    index += 4;
                    break;
                default:
                    text.Append(escape);
                    break;
            }
        }

        return WellFormed(text.ToString());
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Only used when reflection is enabled; an object that cannot be serialized is recorded as its text.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Only used when reflection is enabled; an object that cannot be serialized is recorded as its text.")]
    private static JsonNode? Reflect(object value, int depth)
    {
        if (JsonSerializer.IsReflectionEnabledByDefault)
        {
            try
            {
                var options = _reflection ??= new JsonSerializerOptions
                {
                    ReferenceHandler = ReferenceHandler.IgnoreCycles,
                    NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
                    TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
                };
                return Sanitize(JsonSerializer.SerializeToNode(value, value.GetType(), options), depth);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                Log.Debug($"could not copy a {value.GetType().Name} ({Log.Describe(error)}); recording its text");
            }
        }

        try
        {
            return JsonValue.Create(Cut(WellFormed(value.ToString() ?? ""), PreviewChars));
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return JsonValue.Create($"<{value.GetType().Name}>");
        }
    }

    /// <summary>A copy of <paramref name="node"/> with well-formed strings, cut off 20 levels below the content's top.</summary>
    private static JsonNode? Sanitize(JsonNode? node, int depth)
    {
        switch (node)
        {
            case JsonObject properties:
                if (depth >= MaxDepth)
                {
                    return JsonValue.Create("…");
                }

                var copy = new JsonObject();
                foreach (var (key, item) in properties)
                {
                    copy[WellFormed(key)] = Sanitize(item, depth + 1);
                }

                return copy;
            case JsonArray items:
                if (depth >= MaxDepth)
                {
                    return JsonValue.Create("…");
                }

                var array = new JsonArray();
                foreach (var item in items)
                {
                    array.Add(Sanitize(item, depth + 1));
                }

                return array;
            case JsonValue scalar when scalar.TryGetValue<JsonElement>(out var element):
                // A value parsed from text: read it the way that survives unpaired surrogates.
                return CopyElement(element, depth);
            case JsonValue scalar when scalar.TryGetValue<string>(out var text):
                return JsonValue.Create(WellFormed(text));
            default:
                return node?.DeepClone();
        }
    }
}
