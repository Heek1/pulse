using System.Text;
using Pulse.Core.Otlp;

namespace Pulse.UnitTests.Core;

/// <summary>Builds OTLP protobuf messages field by field (opentelemetry-proto trace/v1).</summary>
internal static class OtlpProto
{
    public static byte[] Request(params byte[][] resourceSpans) => Repeated(1, resourceSpans).ToArray();

    public static byte[] ResourceSpans(byte[]? resource, params byte[][] scopeSpans)
    {
        var writer = Repeated(2, scopeSpans);
        if (resource is not null)
        {
            // After the spans, as an encoder may write it.
            writer.Bytes(1, resource);
        }

        return writer.ToArray();
    }

    public static byte[] Resource(params byte[][] attributes) => Repeated(1, attributes).ToArray();

    public static byte[] ScopeSpans(params byte[][] spans) =>
        Repeated(2, spans).Bytes(1, new ProtoWriter().String(1, "test-scope").ToArray()).ToArray();

    public static byte[] Span(
        string traceId,
        string spanId,
        string? parentSpanId,
        string name,
        ulong start,
        ulong end,
        byte[][]? attributes = null,
        byte[][]? events = null,
        int statusCode = 0,
        string? statusMessage = null,
        int kind = 3)
    {
        var writer = new ProtoWriter()
            .Bytes(1, Convert.FromHexString(traceId))
            .Bytes(2, Convert.FromHexString(spanId))
            .String(3, "vendor=state") // trace_state, which Pulse skips
            .Bytes(4, parentSpanId is null ? [] : Convert.FromHexString(parentSpanId))
            .String(5, name)
            .Varint(6, (ulong)kind)
            .Fixed64(7, start)
            .Fixed64(8, end)
            .Varint(99, 7); // an unknown field
        foreach (var attribute in attributes ?? [])
        {
            writer.Bytes(9, attribute);
        }

        foreach (var spanEvent in events ?? [])
        {
            writer.Bytes(11, spanEvent);
        }

        var status = new ProtoWriter().Varint(3, (ulong)statusCode);
        if (statusMessage is not null)
        {
            status.String(2, statusMessage);
        }

        return writer.Bytes(15, status.ToArray()).ToArray();
    }

    public static byte[] Event(string name, ulong time, params byte[][] attributes) =>
        Repeated(3, attributes).Fixed64(1, time).String(2, name).ToArray();

    public static byte[] KeyValue(string key, byte[] value) => new ProtoWriter().String(1, key).Bytes(2, value).ToArray();

    public static byte[] Str(string value) => new ProtoWriter().String(1, value).ToArray();

    public static byte[] Bool(bool value) => new ProtoWriter().Varint(2, value ? 1UL : 0UL).ToArray();

    public static byte[] Int(long value) => new ProtoWriter().Varint(3, unchecked((ulong)value)).ToArray();

    public static byte[] Double(double value) => new ProtoWriter().Fixed64(4, BitConverter.DoubleToUInt64Bits(value)).ToArray();

    public static byte[] Array(params byte[][] values) => new ProtoWriter().Bytes(5, Repeated(1, values).ToArray()).ToArray();

    public static byte[] List(params byte[][] keyValues) => new ProtoWriter().Bytes(6, Repeated(1, keyValues).ToArray()).ToArray();

    public static byte[] Bytes(byte[] value) => new ProtoWriter().Bytes(7, value).ToArray();

    public static byte[] Utf8(string value) => Encoding.UTF8.GetBytes(value);

    private static ProtoWriter Repeated(int field, byte[][] items)
    {
        var writer = new ProtoWriter();
        foreach (var item in items)
        {
            writer.Bytes(field, item);
        }

        return writer;
    }
}
