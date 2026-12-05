using System.Text.Json;
using Pulse.Core.Ingest;

namespace Pulse.UnitTests.Core;

public sealed class PrivacyCountsTests
{
    [Fact]
    public void Read_TakesTheSdksCounts_ByKind()
    {
        var counts = PrivacyCounts.Read("""
            {"pulse.privacy.email": 2, "pulse.privacy.card": 1, "pulse.privacy.redact_failed": 1,
             "pulse.privacy.order_id": 3, "http.status": 200, "user": "u-1"}
            """);

        counts.ShouldBe(new Dictionary<string, int> { ["card"] = 1, ["email"] = 2, ["order_id"] = 3, ["redact_failed"] = 1 }, ignoreOrder: true);
    }

    [Theory]
    [InlineData("""{"pulse.privacy.Email": 1}""")] // kinds are lowercase
    [InlineData("""{"pulse.privacy.": 1}""")]
    [InlineData("""{"pulse.privacy.9lives": 1}""")]
    [InlineData("""{"pulse.privacy.a-b": 1}""")]
    [InlineData("""{"pulse.privacy.aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa": 1}""")] // 33 characters
    [InlineData("""{"pulse.privacy.email": 0}""")]
    [InlineData("""{"pulse.privacy.email": -3}""")]
    [InlineData("""{"pulse.privacy.email": 1.5}""")]
    [InlineData("""{"pulse.privacy.email": 1000001}""")]
    [InlineData("""{"pulse.privacy.email": "2"}""")]
    [InlineData("""{"pulse.privacy.email": true}""")]
    [InlineData("""{"privacy.email": 2}""")]
    [InlineData("""["pulse.privacy.email"]""")]
    [InlineData("3")]
    [InlineData("{}")]
    public void Read_IgnoresWhatIsNotACount(string json) => PrivacyCounts.Read(json).ShouldBeEmpty();

    [Fact]
    public void Read_OfNothing_IsEmpty()
    {
        PrivacyCounts.Read((string?)null).ShouldBeEmpty();
        PrivacyCounts.Read(default(JsonElement)).ShouldBeEmpty();
    }

    [Fact]
    public void Read_KeepsTheLongestKindAndTheLargestCount()
    {
        var kind = new string('a', 32);

        PrivacyCounts.Read($$"""{"pulse.privacy.{{kind}}": 1000000}""").ShouldBe(new Dictionary<string, int> { [kind] = 1_000_000 });
    }

    [Fact]
    public void Read_KeepsAtMostSixteenKinds_InNameOrder()
    {
        var json = "{" + string.Join(", ", Enumerable.Range(0, 20).Select(i => $"\"pulse.privacy.k{i:00}\": 1")) + "}";

        var counts = PrivacyCounts.Read(json);

        counts.Count.ShouldBe(PrivacyCounts.MaxKindsPerSpan);
        counts.Keys.Order(StringComparer.Ordinal).ShouldBe(Enumerable.Range(0, 16).Select(i => $"k{i:00}"));
    }
}
