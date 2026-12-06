using System.Text.Json;
using System.Text.Json.Nodes;
using Pulse.Core.Otlp;
using static Pulse.UnitTests.Core.OtlpProto;

namespace Pulse.UnitTests.Core;

public sealed class OtlpTracesTests
{
    private const string TraceId = "4bf92f3577b34da6a3ce929d0e0e4736";
    private const ulong Start = 1_796_212_800_000_000_000; // 2026-12-02T12:00:00Z
    private const ulong End = Start + 1_500_000_000;

    [Fact]
    public void Protobuf_ReadsSpansAttributesEventsAndStatus()
    {
        var body = Request(ResourceSpans(
            Resource(KeyValue("service.name", Str("support-bot"))),
            ScopeSpans(Span(
                TraceId, "00F067AA0BA902B7", "1111111111111111", "chat claude-opus-5-5", Start, End,
                attributes:
                [
                    KeyValue("gen_ai.operation.name", Str("chat")),
                    KeyValue("stream", Bool(true)),
                    KeyValue("gen_ai.usage.input_tokens", Int(1200)),
                    KeyValue("gen_ai.request.temperature", Double(0.25)),
                    KeyValue("gen_ai.response.finish_reasons", Array(Str("stop"), Str("length"))),
                    KeyValue("extra", List(KeyValue("nested", Int(-3)))),
                    KeyValue("blob", Bytes([1, 2, 3])),
                ],
                events: [Event("exception", End, KeyValue("exception.message", Str("boom")))],
                statusCode: 2,
                statusMessage: "upstream failed"))));

        var export = OtlpTraces.DecodeProtobuf(body);

        export.Dropped.ShouldBe(0);
        var span = export.Spans.ShouldHaveSingleItem();
        span.TraceId.ShouldBe(TraceId);
        span.SpanId.ShouldBe("00f067aa0ba902b7");
        span.ParentSpanId.ShouldBe("1111111111111111");
        span.Name.ShouldBe("chat claude-opus-5-5");
        span.Kind.ShouldBe(3);
        span.StartTimeUnixNano.ShouldBe(Start);
        span.EndTimeUnixNano.ShouldBe(End);
        span.StatusCode.ShouldBe(2);
        span.StatusMessage.ShouldBe("upstream failed");
        Json(span.Attributes).ShouldBe(
            """{"gen_ai.operation.name":"chat","stream":true,"gen_ai.usage.input_tokens":1200,"gen_ai.request.temperature":0.25,"gen_ai.response.finish_reasons":["stop","length"],"extra":{"nested":-3},"blob":"AQID"}""");
        var spanEvent = span.Events.ShouldHaveSingleItem();
        spanEvent.Name.ShouldBe("exception");
        spanEvent.TimeUnixNano.ShouldBe(End);
        Json(spanEvent.Attributes).ShouldBe("""{"exception.message":"boom"}""");
        Json(span.Resource).ShouldBe("""{"service.name":"support-bot"}""");
    }

    [Fact]
    public void Protobuf_EmptyParent_IsARootSpan()
    {
        var export = OtlpTraces.DecodeProtobuf(Request(ResourceSpans(null, ScopeSpans(Span(TraceId, "00f067aa0ba902b7", null, "root", Start, End)))));

        export.Spans.ShouldHaveSingleItem().ParentSpanId.ShouldBeNull();
    }

    [Fact]
    public void Protobuf_SpansPastTheLimit_AreCounted()
    {
        var spans = Enumerable.Range(1, OtlpLimits.MaxSpans + 3)
            .Select(i => Span(TraceId, i.ToString("x16", System.Globalization.CultureInfo.InvariantCulture), null, "s", Start, End))
            .ToArray();

        var export = OtlpTraces.DecodeProtobuf(Request(ResourceSpans(null, ScopeSpans(spans))));

        export.Spans.Count.ShouldBe(OtlpLimits.MaxSpans);
        export.Dropped.ShouldBe(3);
    }

    [Fact]
    public void Protobuf_TooDeepValues_AreDropped()
    {
        var value = Str("leaf");
        for (var i = 0; i < OtlpLimits.MaxValueDepth + 2; i++)
        {
            value = Array(value);
        }

        var span = OtlpTraces.DecodeProtobuf(Request(ResourceSpans(null, ScopeSpans(
            Span(TraceId, "00f067aa0ba902b7", null, "s", Start, End, attributes: [KeyValue("deep", value)]))))).Spans.Single();

        span.Attributes.Single().Value!.ToJsonString().ShouldNotContain("leaf");
    }

    [Theory]
    [InlineData(new byte[] { 0x0A, 0x05, 0x01 })] // a field longer than the message
    [InlineData(new byte[] { 0x08, 0x01 })] // resource_spans as a varint
    [InlineData(new byte[] { 0x0B })] // a group
    [InlineData(new byte[] { 0x80 })] // a truncated tag
    [InlineData(new byte[] { 0x00 })] // field number zero
    public void Protobuf_MalformedInput_FailsWithAFormatError(byte[] body) =>
        Should.Throw<OtlpFormatException>(() => OtlpTraces.DecodeProtobuf(body));

    [Fact]
    public void Protobuf_EmptyBody_HasNoSpans() => OtlpTraces.DecodeProtobuf([]).Spans.ShouldBeEmpty();

    [Fact]
    public void Json_ReadsTheOtlpJsonEncoding()
    {
        var export = DecodeJson(Fill("""
            {"resourceSpans":[{"resource":{"attributes":[{"key":"service.name","value":{"stringValue":"support-bot"}}]},
             "scopeSpans":[{"scope":{"name":"x"},"spans":[{
               "traceId":"@TraceId@","spanId":"00F067AA0BA902B7","parentSpanId":"",
               "name":"chat","kind":3,"startTimeUnixNano":"@Start@","endTimeUnixNano":@End@,
               "attributes":[
                 {"key":"gen_ai.usage.input_tokens","value":{"intValue":"1200"}},
                 {"key":"ratio","value":{"doubleValue":0.5}},
                 {"key":"ok","value":{"boolValue":true}},
                 {"key":"list","value":{"arrayValue":{"values":[{"stringValue":"a"},{"intValue":2}]}}},
                 {"key":"map","value":{"kvlistValue":{"values":[{"key":"k","value":{"stringValue":"v"}}]}}},
                 {"key":"empty","value":{}}],
               "events":[{"name":"exception","timeUnixNano":"@End@","attributes":[{"key":"exception.message","value":{"stringValue":"boom"}}]}],
               "status":{"code":2,"message":"failed"}}]}]}]}
            """));

        var span = export.Spans.ShouldHaveSingleItem();
        span.SpanId.ShouldBe("00f067aa0ba902b7");
        span.ParentSpanId.ShouldBeNull();
        span.Kind.ShouldBe(3);
        span.StartTimeUnixNano.ShouldBe(Start);
        span.EndTimeUnixNano.ShouldBe(End);
        span.StatusCode.ShouldBe(2);
        span.StatusMessage.ShouldBe("failed");
        Json(span.Attributes).ShouldBe("""{"gen_ai.usage.input_tokens":1200,"ratio":0.5,"ok":true,"list":["a",2],"map":{"k":"v"},"empty":null}""");
        span.Events.ShouldHaveSingleItem().Name.ShouldBe("exception");
        Json(span.Resource).ShouldBe("""{"service.name":"support-bot"}""");
    }

    [Fact]
    public void Json_AcceptsBase64IdsAndEnumNames()
    {
        var traceId = Convert.ToBase64String(Convert.FromHexString(TraceId));
        var spanId = Convert.ToBase64String(Convert.FromHexString("00f067aa0ba902b7"));
        var span = DecodeJson(Fill("""
            {"resourceSpans":[{"scopeSpans":[{"spans":[{"traceId":"@traceId@","spanId":"@spanId@","name":"x",
              "kind":"SPAN_KIND_CLIENT","status":{"code":"STATUS_CODE_ERROR"}}]}]}]}
            """, ("traceId", traceId), ("spanId", spanId))).Spans.Single();

        span.TraceId.ShouldBe(TraceId);
        span.SpanId.ShouldBe("00f067aa0ba902b7");
        span.Kind.ShouldBe(3);
        span.StatusCode.ShouldBe(OtlpTraces.StatusError);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("""{"resourceSpans":{}}""")]
    [InlineData("""{"resourceSpans":[{"scopeSpans":[{"spans":[42]}]}]}""")]
    public void Json_WrongShapes_FailWithAFormatError(string body) =>
        Should.Throw<OtlpFormatException>(() => DecodeJson(body));

    [Fact]
    public void Json_EmptyRequest_HasNoSpans() => DecodeJson("{}").Spans.ShouldBeEmpty();

    [Fact]
    public void Time_ConvertsUnixNanoseconds()
    {
        OtlpTraces.Time(Start).ShouldBe(new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero));
        OtlpTraces.Time(0).ShouldBeNull();
    }

    private static string Fill(string json, params (string Name, string Value)[] values)
    {
        json = json.Replace("@TraceId@", TraceId, StringComparison.Ordinal)
            .Replace("@Start@", Start.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("@End@", End.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
        foreach (var (name, value) in values)
        {
            json = json.Replace("@" + name + "@", value, StringComparison.Ordinal);
        }

        return json;
    }

    private static OtlpExport DecodeJson(string json)
    {
        using var document = JsonDocument.Parse(json);
        return OtlpTraces.DecodeJson(document.RootElement);
    }

    private static string Json(IReadOnlyList<OtlpKeyValue> attributes)
    {
        var json = new JsonObject();
        foreach (var attribute in attributes)
        {
            json[attribute.Key] = attribute.Value?.DeepClone();
        }

        return json.ToJsonString();
    }
}
