using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Pulse.Llm;

/// <summary>A span as the ingest API takes it (docs/api/ingest.md), already cleaned.</summary>
internal sealed class WireSpan
{
    public required string TraceId { get; init; }
    public required string SpanId { get; init; }
    public string? ParentSpanId { get; init; }
    public required string Kind { get; init; }
    public required string Name { get; init; }
    public required DateTimeOffset StartedAt { get; init; }
    public required DateTimeOffset EndedAt { get; init; }
    public required string Status { get; init; }
    public string? ErrorMessage { get; init; }
    public string? Provider { get; init; }
    public string? Model { get; init; }
    public long? InputTokens { get; init; }
    public long? OutputTokens { get; init; }
    public JsonNode? Input { get; init; }
    public JsonNode? Output { get; init; }
    public List<KeyValuePair<string, object?>>? Attributes { get; init; }
    public WireTrace? Trace { get; init; }

    /// <summary>Writes the span as one JSON object.</summary>
    public void WriteTo(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        writer.WriteString("traceId", TraceId);
        writer.WriteString("spanId", SpanId);
        WriteOptional(writer, "parentSpanId", ParentSpanId);
        writer.WriteString("kind", Kind);
        writer.WriteString("name", Name);
        writer.WriteString("startedAt", Timestamp(StartedAt));
        writer.WriteString("endedAt", Timestamp(EndedAt));
        writer.WriteString("status", Status);
        WriteOptional(writer, "errorMessage", ErrorMessage);
        WriteOptional(writer, "provider", Provider);
        WriteOptional(writer, "model", Model);
        if (InputTokens is { } input)
        {
            writer.WriteNumber("inputTokens", input);
        }

        if (OutputTokens is { } output)
        {
            writer.WriteNumber("outputTokens", output);
        }

        if (Input is not null)
        {
            writer.WritePropertyName("input");
            Input.WriteTo(writer);
        }

        if (Output is not null)
        {
            writer.WritePropertyName("output");
            Output.WriteTo(writer);
        }

        if (Attributes is not null)
        {
            writer.WriteStartObject("attributes");
            foreach (var (key, value) in Attributes)
            {
                writer.WritePropertyName(key);
                WriteScalar(writer, value);
            }

            writer.WriteEndObject();
        }

        Trace?.WriteTo(writer);
        writer.WriteEndObject();
    }

    /// <summary>UTC with microseconds, as the API stores it.</summary>
    private static string Timestamp(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", CultureInfo.InvariantCulture);

    internal static void WriteOptional(Utf8JsonWriter writer, string name, string? value)
    {
        if (value is not null)
        {
            writer.WriteString(name, value);
        }
    }

    private static void WriteScalar(Utf8JsonWriter writer, object? value)
    {
        switch (value)
        {
            case null:
                writer.WriteNullValue();
                break;
            case bool flag:
                writer.WriteBooleanValue(flag);
                break;
            case long number:
                writer.WriteNumberValue(number);
                break;
            case double number:
                writer.WriteNumberValue(number);
                break;
            default:
                writer.WriteStringValue((string)value);
                break;
        }
    }
}

/// <summary>The trace-level fields a root span carries.</summary>
internal sealed class WireTrace
{
    public string? Name { get; init; }
    public string? UserRef { get; init; }
    public string? SessionRef { get; init; }
    public List<string>? Tags { get; init; }
    public JsonObject? Metadata { get; init; }

    public void WriteTo(Utf8JsonWriter writer)
    {
        writer.WriteStartObject("trace");
        WireSpan.WriteOptional(writer, "name", Name);
        WireSpan.WriteOptional(writer, "userRef", UserRef);
        WireSpan.WriteOptional(writer, "sessionRef", SessionRef);
        if (Tags is not null)
        {
            writer.WriteStartArray("tags");
            foreach (var tag in Tags)
            {
                writer.WriteStringValue(tag);
            }

            writer.WriteEndArray();
        }

        if (Metadata is not null)
        {
            writer.WritePropertyName("metadata");
            Metadata.WriteTo(writer);
        }

        writer.WriteEndObject();
    }
}
