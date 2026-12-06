using System.Text;
using Pulse.Core.Otlp;

namespace Pulse.UnitTests.Core;

public sealed class OtlpResponseTests
{
    [Fact]
    public void FullSuccess_IsAnEmptyMessage()
    {
        OtlpResponse.Success(0, null, protobuf: true).ShouldBeEmpty();
        Encoding.UTF8.GetString(OtlpResponse.Success(0, "ignored", protobuf: false)).ShouldBe("{}");
    }

    [Fact]
    public void PartialSuccess_InProtobuf_CountsTheRejectedSpans()
    {
        var body = OtlpResponse.Success(3, "span x.name is required.", protobuf: true);

        var reader = new ProtoReader(body);
        reader.TryReadTag(out var field, out var wire).ShouldBeTrue();
        (field, wire).ShouldBe((1, WireType.Len));
        var partial = new ProtoReader(reader.ReadBytes());
        partial.TryReadTag(out field, out _).ShouldBeTrue();
        field.ShouldBe(1);
        partial.ReadVarint().ShouldBe(3UL);
        partial.TryReadTag(out field, out _).ShouldBeTrue();
        field.ShouldBe(2);
        partial.ReadString().ShouldBe("span x.name is required.");
        partial.TryReadTag(out _, out _).ShouldBeFalse();
    }

    [Fact]
    public void PartialSuccess_InJson_WritesTheCountAsAString() =>
        Encoding.UTF8.GetString(OtlpResponse.Success(2, "why", protobuf: false))
            .ShouldBe("""{"partialSuccess":{"rejectedSpans":"2","errorMessage":"why"}}""");

    [Fact]
    public void Status_IsAGoogleRpcStatus()
    {
        Encoding.UTF8.GetString(OtlpResponse.Status(OtlpResponse.InvalidArgument, "bad", protobuf: false)).ShouldBe("""{"code":3,"message":"bad"}""");

        var reader = new ProtoReader(OtlpResponse.Status(OtlpResponse.Unavailable, "later", protobuf: true));
        reader.TryReadTag(out var field, out _).ShouldBeTrue();
        field.ShouldBe(1);
        reader.ReadVarint().ShouldBe(14UL);
        reader.TryReadTag(out field, out _).ShouldBeTrue();
        field.ShouldBe(2);
        reader.ReadString().ShouldBe("later");
    }
}
