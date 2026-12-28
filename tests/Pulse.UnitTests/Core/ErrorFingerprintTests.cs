using Pulse.Core.Errors;
using Pulse.Core.Ingest;

namespace Pulse.UnitTests.Core;

public sealed class ErrorFingerprintTests
{
    [Theory]
    [InlineData("APITimeoutError: Request timed out after 30 s", "apitimeouterror: request timed out after # s")]
    [InlineData("Timed out after 30.5s", "timed out after #")]
    [InlineData("Timed out after 1200ms", "timed out after #ms")]
    [InlineData("Order 88213 was not found", "order # was not found")]
    [InlineData("order-88213 was not found", "order-# was not found")]
    [InlineData("Trace 4bf92f3577b34da6a3ce929d0e0e4736 is gone", "trace # is gone")]
    [InlineData("No row with id 0193a5c2-7a1e-7cc3-98c4-dc0c0c07398f", "no row with id #")]
    [InlineData("request id: req_011CQabcdEFGH", "request id: req_#")]
    [InlineData("connect ECONNREFUSED 10.0.0.12:5432", "connect econnrefused #:#")]
    [InlineData("GET https://api.example.com/v1/orders/88213?page=2 failed", "get https://api.example.com/v1/orders/#?page=# failed")]
    [InlineData("Expired at 2026-12-28T10:04:11Z", "expired at #:#:#z")]
    [InlineData("missing ids [1, 2, 3]", "missing ids [#]")]
    [InlineData("missing ids [7]", "missing ids [#]")]
    [InlineData("  spaced\t out  \nand a second line", "spaced out")]
    public void ThePartsThatVary_AreTakenOut(string message, string pattern) =>
        ErrorFingerprint.Pattern(message).ShouldBe(pattern);

    [Theory]
    [InlineData("RateLimitError: Error code: 429 - Rate limit reached", "ratelimiterror: error code: 429 - rate limit reached")]
    [InlineData("OrderServiceError: 503 Service Unavailable", "orderserviceerror: 503 service unavailable")]
    [InlineData("The model `gpt-4.1-mini` does not exist", "the model `gpt-4.1-mini` does not exist")]
    [InlineData("KeyError: 'total_2'", "keyerror: 'total_2'")]
    [InlineData("invalid utf8", "invalid utf8")]
    public void ThePartsThatTellErrorsApart_Stay(string message, string pattern) =>
        ErrorFingerprint.Pattern(message).ShouldBe(pattern);

    [Fact]
    public void AStatusCode_IsNotAnAmount()
    {
        ErrorFingerprint.Pattern("used 429 tokens").ShouldBe("used # tokens");
        ErrorFingerprint.Pattern("status 429").ShouldBe("status 429");
        ErrorFingerprint.Pattern("status 200").ShouldBe("status #");
    }

    [Fact]
    public void MaskedValues_AreTheSameWhicheverValueTheyHide()
    {
        ErrorFingerprint.Pattern("No account for <email:kfbnoaedlh>").ShouldBe("no account for <email>");
        ErrorFingerprint.Pattern("No account for <email:abcdefghij>").ShouldBe("no account for <email>");
        ErrorFingerprint.Pattern("expected <b> but got <br:zzz>").ShouldBe("expected <b> but got <br:zzz>");
    }

    [Fact]
    public void AFingerprint_IsTheStepAndThePattern()
    {
        var timeout = ErrorFingerprint.Of(SpanKind.Llm, "draft_answer", "Timed out after 30 s");

        ErrorFingerprint.Of(SpanKind.Llm, "draft_answer", "Timed out after 12 s").ShouldBe(timeout);
        ErrorFingerprint.Of(SpanKind.Llm, "draft_answer", "Rate limited").ShouldNotBe(timeout);
        ErrorFingerprint.Of(SpanKind.Llm, "classify", "Timed out after 30 s").ShouldNotBe(timeout);
        ErrorFingerprint.Of(SpanKind.Tool, "draft_answer", "Timed out after 30 s").ShouldNotBe(timeout);
        ErrorFingerprint.Of(SpanKind.Tool, "GET /orders/88213", null).ShouldBe(ErrorFingerprint.Of(SpanKind.Tool, "GET /orders/90000", "  "));
    }

    [Fact]
    public void AFingerprint_DoesNotChangeBetweenVersions() =>
        // Stored with every failed span: a change here splits each error into one before and one after.
        ErrorFingerprint.Of(SpanKind.Tool, "lookup_order", "OrderServiceError: 503 Service Unavailable")
            .ShouldBe(Guid.Parse("10aa3e50-1b18-5331-5f1d-c94dc14929a0"));

    [Fact]
    public void AVeryLongMessage_IsComparedByItsStart()
    {
        var start = string.Concat(Enumerable.Repeat("word ", 80));

        ErrorFingerprint.Pattern(start + "one").ShouldBe(ErrorFingerprint.Pattern(start + "two"));
        ErrorFingerprint.Pattern(start).Length.ShouldBeLessThanOrEqualTo(300);
    }
}
