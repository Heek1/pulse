using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Pulse.Core.Otlp;

/// <summary>Limits on an OTLP trace export request (docs/decisions/0030).</summary>
public static class OtlpLimits
{
    /// <summary>The largest request body, before and after decompression.</summary>
    public const int MaxBodyBytes = 4 * 1024 * 1024;

    /// <summary>Spans read from one request; any more are rejected and reported.</summary>
    public const int MaxSpans = 2_000;

    /// <summary>Attributes read from one span, event or resource; any more are ignored.</summary>
    public const int MaxAttributes = 128;

    /// <summary>Events read from one span; any more are ignored.</summary>
    public const int MaxEvents = 128;

    /// <summary>How deeply arrays and key-value lists may nest in an attribute value.</summary>
    public const int MaxValueDepth = 8;
}

/// <summary>An attribute (OTLP <c>KeyValue</c>): a key and its value as JSON.</summary>
public sealed record OtlpKeyValue(string Key, JsonNode? Value);

/// <summary>A span event, such as an exception or a GenAI message.</summary>
public sealed record OtlpEvent(string Name, ulong TimeUnixNano, IReadOnlyList<OtlpKeyValue> Attributes);

/// <summary>One span of an OTLP export, with its resource's attributes.</summary>
public sealed record OtlpSpan(
    string TraceId,
    string SpanId,
    string? ParentSpanId,
    string Name,
    int Kind,
    ulong StartTimeUnixNano,
    ulong EndTimeUnixNano,
    IReadOnlyList<OtlpKeyValue> Attributes,
    IReadOnlyList<OtlpEvent> Events,
    int StatusCode,
    string? StatusMessage,
    IReadOnlyList<OtlpKeyValue> Resource);

/// <summary>The spans of an export, and how many were past <see cref="OtlpLimits.MaxSpans"/>.</summary>
public sealed record OtlpExport(IReadOnlyList<OtlpSpan> Spans, int Dropped);

/// <summary>
/// Reads an OTLP <c>ExportTraceServiceRequest</c> (opentelemetry-proto
/// <c>collector/trace/v1</c>) in its protobuf or JSON encoding. Only the fields
/// Pulse uses are read; the rest are skipped. Malformed input fails with
/// <see cref="OtlpFormatException"/>.
/// </summary>
public static class OtlpTraces
{
    /// <summary>OTLP status code for a failed span.</summary>
    public const int StatusError = 2;

    private static readonly IReadOnlyList<OtlpKeyValue> NoAttributes = [];

    private static readonly JsonElement EmptyArray = JsonDocument.Parse("[]").RootElement.Clone();

    public static OtlpExport DecodeProtobuf(ReadOnlySpan<byte> body)
    {
        var spans = new List<OtlpSpan>();
        var dropped = 0;
        var reader = new ProtoReader(body);
        while (reader.TryReadTag(out var field, out var wire))
        {
            if (field != 1)
            {
                reader.Skip(wire);
                continue;
            }

            ProtoReader.Expect(wire, WireType.Len);
            dropped += ResourceSpans(reader.ReadBytes(), spans);
        }

        return new OtlpExport(spans, dropped);
    }

    public static OtlpExport DecodeJson(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new OtlpFormatException("The request must be a JSON object with resourceSpans.");
        }

        var spans = new List<OtlpSpan>();
        var dropped = 0;
        foreach (var resourceSpans in Array(root, "resourceSpans"))
        {
            var resource = resourceSpans.TryGetProperty("resource", out var r) && r.ValueKind == JsonValueKind.Object
                ? JsonAttributes(r)
                : NoAttributes;
            foreach (var scopeSpans in Array(resourceSpans, "scopeSpans"))
            {
                foreach (var span in Array(scopeSpans, "spans"))
                {
                    if (spans.Count >= OtlpLimits.MaxSpans)
                    {
                        dropped++;
                        continue;
                    }

                    spans.Add(JsonSpan(span, resource));
                }
            }
        }

        return new OtlpExport(spans, dropped);
    }

    /// <summary>Unix nanoseconds as a time, or <see langword="null"/> when unset or out of range.</summary>
    public static DateTimeOffset? Time(ulong unixNano)
    {
        if (unixNano == 0 || unixNano / 100 > (ulong)(DateTimeOffset.MaxValue.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks))
        {
            return null;
        }

        return DateTimeOffset.UnixEpoch.AddTicks((long)(unixNano / 100));
    }

    // --- Protobuf ---------------------------------------------------------------

    private static int ResourceSpans(ReadOnlySpan<byte> message, List<OtlpSpan> spans)
    {
        // The resource may follow its spans on the wire, so spans get it once the message is read.
        var resource = NoAttributes;
        var first = spans.Count;
        var dropped = 0;
        var reader = new ProtoReader(message);
        while (reader.TryReadTag(out var field, out var wire))
        {
            switch (field)
            {
                case 1:
                    ProtoReader.Expect(wire, WireType.Len);
                    resource = Resource(reader.ReadBytes());
                    break;
                case 2:
                    ProtoReader.Expect(wire, WireType.Len);
                    dropped += ScopeSpans(reader.ReadBytes(), spans);
                    break;
                default:
                    reader.Skip(wire);
                    break;
            }
        }

        for (var i = first; i < spans.Count; i++)
        {
            spans[i] = spans[i] with { Resource = resource };
        }

        return dropped;
    }

    private static List<OtlpKeyValue> Resource(ReadOnlySpan<byte> message)
    {
        var attributes = new List<OtlpKeyValue>();
        var reader = new ProtoReader(message);
        while (reader.TryReadTag(out var field, out var wire))
        {
            if (field == 1)
            {
                ProtoReader.Expect(wire, WireType.Len);
                AddAttribute(attributes, reader.ReadBytes());
            }
            else
            {
                reader.Skip(wire);
            }
        }

        return attributes;
    }

    private static int ScopeSpans(ReadOnlySpan<byte> message, List<OtlpSpan> spans)
    {
        var dropped = 0;
        var reader = new ProtoReader(message);
        while (reader.TryReadTag(out var field, out var wire))
        {
            if (field != 2)
            {
                reader.Skip(wire);
                continue;
            }

            ProtoReader.Expect(wire, WireType.Len);
            var span = reader.ReadBytes();
            if (spans.Count >= OtlpLimits.MaxSpans)
            {
                dropped++;
                continue;
            }

            spans.Add(Span(span));
        }

        return dropped;
    }

    private static OtlpSpan Span(ReadOnlySpan<byte> message)
    {
        string traceId = string.Empty, spanId = string.Empty, name = string.Empty;
        string? parentSpanId = null, statusMessage = null;
        int kind = 0, statusCode = 0;
        ulong start = 0, end = 0;
        var attributes = new List<OtlpKeyValue>();
        var events = new List<OtlpEvent>();
        var reader = new ProtoReader(message);
        while (reader.TryReadTag(out var field, out var wire))
        {
            switch (field)
            {
                case 1:
                    ProtoReader.Expect(wire, WireType.Len);
                    traceId = Convert.ToHexStringLower(reader.ReadBytes());
                    break;
                case 2:
                    ProtoReader.Expect(wire, WireType.Len);
                    spanId = Convert.ToHexStringLower(reader.ReadBytes());
                    break;
                case 4:
                    ProtoReader.Expect(wire, WireType.Len);
                    var parent = reader.ReadBytes();
                    parentSpanId = parent.IsEmpty ? null : Convert.ToHexStringLower(parent);
                    break;
                case 5:
                    ProtoReader.Expect(wire, WireType.Len);
                    name = reader.ReadString();
                    break;
                case 6:
                    ProtoReader.Expect(wire, WireType.Varint);
                    kind = (int)Math.Min(reader.ReadVarint(), int.MaxValue);
                    break;
                case 7:
                    ProtoReader.Expect(wire, WireType.Fixed64);
                    start = reader.ReadFixed64();
                    break;
                case 8:
                    ProtoReader.Expect(wire, WireType.Fixed64);
                    end = reader.ReadFixed64();
                    break;
                case 9:
                    ProtoReader.Expect(wire, WireType.Len);
                    AddAttribute(attributes, reader.ReadBytes());
                    break;
                case 11:
                    ProtoReader.Expect(wire, WireType.Len);
                    var spanEvent = reader.ReadBytes();
                    if (events.Count < OtlpLimits.MaxEvents)
                    {
                        events.Add(Event(spanEvent));
                    }

                    break;
                case 15:
                    ProtoReader.Expect(wire, WireType.Len);
                    (statusCode, statusMessage) = Status(reader.ReadBytes());
                    break;
                default:
                    reader.Skip(wire);
                    break;
            }
        }

        return new OtlpSpan(traceId, spanId, parentSpanId, name, kind, start, end, attributes, events, statusCode, statusMessage, NoAttributes);
    }

    private static OtlpEvent Event(ReadOnlySpan<byte> message)
    {
        var name = string.Empty;
        ulong time = 0;
        var attributes = new List<OtlpKeyValue>();
        var reader = new ProtoReader(message);
        while (reader.TryReadTag(out var field, out var wire))
        {
            switch (field)
            {
                case 1:
                    ProtoReader.Expect(wire, WireType.Fixed64);
                    time = reader.ReadFixed64();
                    break;
                case 2:
                    ProtoReader.Expect(wire, WireType.Len);
                    name = reader.ReadString();
                    break;
                case 3:
                    ProtoReader.Expect(wire, WireType.Len);
                    AddAttribute(attributes, reader.ReadBytes());
                    break;
                default:
                    reader.Skip(wire);
                    break;
            }
        }

        return new OtlpEvent(name, time, attributes);
    }

    private static (int Code, string? Message) Status(ReadOnlySpan<byte> message)
    {
        var code = 0;
        string? text = null;
        var reader = new ProtoReader(message);
        while (reader.TryReadTag(out var field, out var wire))
        {
            switch (field)
            {
                case 2:
                    ProtoReader.Expect(wire, WireType.Len);
                    text = reader.ReadString();
                    break;
                case 3:
                    ProtoReader.Expect(wire, WireType.Varint);
                    code = (int)Math.Min(reader.ReadVarint(), int.MaxValue);
                    break;
                default:
                    reader.Skip(wire);
                    break;
            }
        }

        return (code, string.IsNullOrEmpty(text) ? null : text);
    }

    private static void AddAttribute(List<OtlpKeyValue> attributes, ReadOnlySpan<byte> keyValue)
    {
        if (attributes.Count >= OtlpLimits.MaxAttributes)
        {
            return;
        }

        var (key, value) = KeyValue(keyValue, depth: 0);
        if (key.Length > 0)
        {
            attributes.Add(new OtlpKeyValue(key, value));
        }
    }

    private static (string Key, JsonNode? Value) KeyValue(ReadOnlySpan<byte> message, int depth)
    {
        var key = string.Empty;
        JsonNode? value = null;
        var reader = new ProtoReader(message);
        while (reader.TryReadTag(out var field, out var wire))
        {
            switch (field)
            {
                case 1:
                    ProtoReader.Expect(wire, WireType.Len);
                    key = reader.ReadString();
                    break;
                case 2:
                    ProtoReader.Expect(wire, WireType.Len);
                    value = AnyValue(reader.ReadBytes(), depth);
                    break;
                default:
                    reader.Skip(wire);
                    break;
            }
        }

        return (key, value);
    }

    private static JsonNode? AnyValue(ReadOnlySpan<byte> message, int depth)
    {
        JsonNode? value = null;
        var reader = new ProtoReader(message);
        while (reader.TryReadTag(out var field, out var wire))
        {
            switch (field)
            {
                case 1:
                    ProtoReader.Expect(wire, WireType.Len);
                    value = JsonValue.Create(reader.ReadString());
                    break;
                case 2:
                    ProtoReader.Expect(wire, WireType.Varint);
                    value = JsonValue.Create(reader.ReadVarint() != 0);
                    break;
                case 3:
                    ProtoReader.Expect(wire, WireType.Varint);
                    value = JsonValue.Create(unchecked((long)reader.ReadVarint()));
                    break;
                case 4:
                    ProtoReader.Expect(wire, WireType.Fixed64);
                    var number = BitConverter.UInt64BitsToDouble(reader.ReadFixed64());
                    value = double.IsFinite(number) ? JsonValue.Create(number) : JsonValue.Create(number.ToString(CultureInfo.InvariantCulture));
                    break;
                case 5:
                    ProtoReader.Expect(wire, WireType.Len);
                    value = depth < OtlpLimits.MaxValueDepth ? ArrayValue(reader.ReadBytes(), depth + 1) : Skipped(ref reader);
                    break;
                case 6:
                    ProtoReader.Expect(wire, WireType.Len);
                    value = depth < OtlpLimits.MaxValueDepth ? KeyValueList(reader.ReadBytes(), depth + 1) : Skipped(ref reader);
                    break;
                case 7:
                    ProtoReader.Expect(wire, WireType.Len);
                    value = JsonValue.Create(Convert.ToBase64String(reader.ReadBytes()));
                    break;
                default:
                    reader.Skip(wire);
                    break;
            }
        }

        return value;
    }

    private static JsonNode? Skipped(ref ProtoReader reader)
    {
        reader.ReadBytes();
        return null;
    }

    private static JsonArray ArrayValue(ReadOnlySpan<byte> message, int depth)
    {
        var array = new JsonArray();
        var reader = new ProtoReader(message);
        while (reader.TryReadTag(out var field, out var wire))
        {
            if (field == 1 && array.Count < OtlpLimits.MaxAttributes)
            {
                ProtoReader.Expect(wire, WireType.Len);
                array.Add(AnyValue(reader.ReadBytes(), depth));
            }
            else
            {
                reader.Skip(wire);
            }
        }

        return array;
    }

    private static JsonObject KeyValueList(ReadOnlySpan<byte> message, int depth)
    {
        var list = new JsonObject();
        var reader = new ProtoReader(message);
        while (reader.TryReadTag(out var field, out var wire))
        {
            if (field == 1 && list.Count < OtlpLimits.MaxAttributes)
            {
                ProtoReader.Expect(wire, WireType.Len);
                var (key, value) = KeyValue(reader.ReadBytes(), depth);
                list[key] = value;
            }
            else
            {
                reader.Skip(wire);
            }
        }

        return list;
    }

    // --- JSON -------------------------------------------------------------------

    private static OtlpSpan JsonSpan(JsonElement span, IReadOnlyList<OtlpKeyValue> resource)
    {
        if (span.ValueKind != JsonValueKind.Object)
        {
            throw new OtlpFormatException("Each span must be a JSON object.");
        }

        var events = new List<OtlpEvent>();
        foreach (var item in Array(span, "events"))
        {
            if (events.Count >= OtlpLimits.MaxEvents)
            {
                break;
            }

            events.Add(new OtlpEvent(Text(item, "name") ?? string.Empty, Unsigned(item, "timeUnixNano"), JsonAttributes(item)));
        }

        var (statusCode, statusMessage) = (0, (string?)null);
        if (span.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.Object)
        {
            statusCode = Enum(status, "code", "STATUS_CODE_", ["UNSET", "OK", "ERROR"]);
            statusMessage = Text(status, "message") is { Length: > 0 } message ? message : null;
        }

        var parent = Id(Text(span, "parentSpanId"));
        return new OtlpSpan(
            Id(Text(span, "traceId")),
            Id(Text(span, "spanId")),
            parent.Length == 0 ? null : parent,
            Text(span, "name") ?? string.Empty,
            Enum(span, "kind", "SPAN_KIND_", ["UNSPECIFIED", "INTERNAL", "SERVER", "CLIENT", "PRODUCER", "CONSUMER"]),
            Unsigned(span, "startTimeUnixNano"),
            Unsigned(span, "endTimeUnixNano"),
            JsonAttributes(span),
            events,
            statusCode,
            statusMessage,
            resource);
    }

    private static List<OtlpKeyValue> JsonAttributes(JsonElement owner)
    {
        var attributes = new List<OtlpKeyValue>();
        foreach (var item in Array(owner, "attributes"))
        {
            if (attributes.Count >= OtlpLimits.MaxAttributes)
            {
                break;
            }

            if (Text(item, "key") is { Length: > 0 } key)
            {
                attributes.Add(new OtlpKeyValue(key, item.TryGetProperty("value", out var value) ? JsonAnyValue(value, 0) : null));
            }
        }

        return attributes;
    }

    private static JsonNode? JsonAnyValue(JsonElement value, int depth)
    {
        if (value.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var property in value.EnumerateObject())
        {
            switch (property.Name)
            {
                case "stringValue" when property.Value.ValueKind == JsonValueKind.String:
                    return JsonValue.Create(property.Value.GetString());
                case "boolValue" when property.Value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                    return JsonValue.Create(property.Value.GetBoolean());
                case "intValue":
                    return Int(property.Value) is { } whole ? JsonValue.Create(whole) : null;
                case "doubleValue" when property.Value.ValueKind == JsonValueKind.Number:
                    return JsonValue.Create(property.Value.GetDouble());
                case "doubleValue" when property.Value.ValueKind == JsonValueKind.String:
                    return JsonValue.Create(property.Value.GetString());
                case "bytesValue" when property.Value.ValueKind == JsonValueKind.String:
                    return JsonValue.Create(property.Value.GetString());
                case "arrayValue" when depth < OtlpLimits.MaxValueDepth:
                    var array = new JsonArray();
                    foreach (var item in Array(property.Value, "values"))
                    {
                        if (array.Count >= OtlpLimits.MaxAttributes)
                        {
                            break;
                        }

                        array.Add(JsonAnyValue(item, depth + 1));
                    }

                    return array;
                case "kvlistValue" when depth < OtlpLimits.MaxValueDepth:
                    var list = new JsonObject();
                    foreach (var item in Array(property.Value, "values"))
                    {
                        if (list.Count >= OtlpLimits.MaxAttributes)
                        {
                            break;
                        }

                        if (Text(item, "key") is { Length: > 0 } key)
                        {
                            list[key] = item.TryGetProperty("value", out var inner) ? JsonAnyValue(inner, depth + 1) : null;
                        }
                    }

                    return list;
            }
        }

        return null;
    }

    private static JsonElement.ArrayEnumerator Array(JsonElement owner, string name)
    {
        if (owner.ValueKind != JsonValueKind.Object || !owner.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return EmptyArray.EnumerateArray();
        }

        if (value.ValueKind != JsonValueKind.Array)
        {
            throw new OtlpFormatException($"'{name}' must be an array.");
        }

        return value.EnumerateArray();
    }

    private static string? Text(JsonElement owner, string name) =>
        owner.ValueKind == JsonValueKind.Object && owner.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static ulong Unsigned(JsonElement owner, string name)
    {
        if (!owner.TryGetProperty(name, out var value))
        {
            return 0;
        }

        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetUInt64(out var number) => number,
            JsonValueKind.String when ulong.TryParse(value.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var number) => number,
            _ => 0,
        };
    }

    private static long? Int(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Number when value.TryGetInt64(out var number) => number,
        JsonValueKind.String when long.TryParse(value.GetString(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number) => number,
        _ => null,
    };

    /// <summary>An enum as its number, or as its name (which some JSON encoders write).</summary>
    private static int Enum(JsonElement owner, string name, string prefix, IReadOnlyList<string> names)
    {
        if (!owner.TryGetProperty(name, out var value))
        {
            return 0;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number))
        {
            return number;
        }

        if (value.ValueKind == JsonValueKind.String && value.GetString() is { } text && text.StartsWith(prefix, StringComparison.Ordinal))
        {
            var index = names.ToList().IndexOf(text[prefix.Length..]);
            return Math.Max(index, 0);
        }

        return 0;
    }

    /// <summary>
    /// A trace or span id in lower-case hex, as OTLP/JSON writes them. Ids in
    /// base64, as a generic protobuf JSON encoder would write them, are converted.
    /// </summary>
    private static string Id(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        if (text.Length is 12 or 24 && !text.All(char.IsAsciiHexDigit))
        {
            var bytes = new byte[18];
            if (Convert.TryFromBase64String(text, bytes, out var written) && written is 8 or 16)
            {
                return Convert.ToHexStringLower(bytes.AsSpan(0, written));
            }
        }

#pragma warning disable CA1308 // OTLP ids are lower-case hex.
        return text.ToLowerInvariant();
#pragma warning restore CA1308
    }
}
