using System.Text.Json;
using Pulse.Core.Ask;

namespace Pulse.UnitTests.Core;

/// <summary>
/// The allow-list a model's answer passes before Ask Pulse runs it, and what the
/// model is told (docs/decisions/0029).
/// </summary>
public sealed class AskRulesTests
{
    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [Fact]
    public void Validate_FillsInTheDefaults_ForAnEmptyQuery()
    {
        var result = AskRules.Validate(Json("{}"));

        result.IsValid.ShouldBeTrue();
        result.Query.ShouldBe(AskRules.Default);
        result.Errors.ShouldBeEmpty();
    }

    [Fact]
    public void Validate_TakesEveryField_Trimmed_WithProvidersInLowerCase_AndTagsOnce()
    {
        var result = AskRules.Validate(Json("""
            {
              "window": "7d", "status": "error", "provider": " OpenAI ", "model": "gpt-4.1-mini",
              "user": "user-42", "session": "s-1", "tags": ["beta", " beta", "eu"], "name": "answer_ticket",
              "minDurationMs": 2000.0, "minCostUsd": 0.05, "feedback": "down",
              "sort": "slowest", "answer": "total", "limit": 5
            }
            """));

        var query = result.Query.ShouldNotBeNull();
        query.Tags.ShouldBe(["beta", "eu"]);
        (query with { Tags = [] }).ShouldBe(new AskQuery(
            "7d", "error", "openai", "gpt-4.1-mini", "user-42", "s-1", [], "answer_ticket", 2000, 0.05, "down", "slowest", "total", 5));
    }

    [Fact]
    public void Validate_SkipsNulls()
    {
        var result = AskRules.Validate(Json("""{ "window": "1h", "status": null, "tags": null, "limit": null }"""));

        result.Query.ShouldBe(AskRules.Default with { Window = "1h" });
    }

    [Theory]
    [InlineData("""{ "sql": "DROP TABLE traces" }""", "\"sql\" is not a field Ask Pulse knows.")]
    [InlineData("""{ "window": "93d" }""", "\"window\" must be a window such as 24h, 7d or yesterday.")]
    [InlineData("""{ "window": "0h" }""", "\"window\" must be a window such as 24h, 7d or yesterday.")]
    [InlineData("""{ "window": "last-month" }""", "\"window\" must be a window such as 24h, 7d or yesterday.")]
    [InlineData("""{ "window": 24 }""", "\"window\" must be a window such as 24h, 7d or yesterday.")]
    [InlineData("""{ "status": "failed" }""", "\"status\" must be one of ok, error.")]
    [InlineData("""{ "provider": "open ai" }""", "\"provider\" must be a provider id such as openai.")]
    [InlineData("""{ "model": "" }""", "\"model\" must be 1 to 128 characters, without control characters.")]
    [InlineData("""{ "user": "a\u0000b" }""", "\"user\" must be 1 to 256 characters, without control characters.")]
    [InlineData("""{ "name": 7 }""", "\"name\" must be text.")]
    [InlineData("""{ "tags": "beta" }""", "\"tags\" must be a list of at most 10 tags.")]
    [InlineData("""{ "tags": ["a","b","c","d","e","f","g","h","i","j","k"] }""", "\"tags\" must be a list of at most 10 tags.")]
    [InlineData("""{ "tags": [1] }""", "\"tags\" must be text.")]
    [InlineData("""{ "minDurationMs": -1 }""", "\"minDurationMs\" must be a whole number from 0 to 7948800000.")]
    [InlineData("""{ "minDurationMs": 1.5 }""", "\"minDurationMs\" must be a whole number from 0 to 7948800000.")]
    [InlineData("""{ "minCostUsd": -0.01 }""", "\"minCostUsd\" must be a number of US dollars from 0 to 1000000.")]
    [InlineData("""{ "minCostUsd": "1" }""", "\"minCostUsd\" must be a number of US dollars from 0 to 1000000.")]
    [InlineData("""{ "feedback": "thumbs up" }""", "\"feedback\" must be one of up, down, any, comment.")]
    [InlineData("""{ "sort": "cheapest" }""", "\"sort\" must be one of newest, slowest, costliest.")]
    [InlineData("""{ "answer": "chart" }""", "\"answer\" must be one of list, total.")]
    [InlineData("""{ "limit": 0 }""", "\"limit\" must be a whole number from 1 to 100.")]
    [InlineData("""{ "limit": 101 }""", "\"limit\" must be a whole number from 1 to 100.")]
    public void Validate_RefusesAnythingOutsideTheAllowList(string json, string error)
    {
        var result = AskRules.Validate(Json(json));

        result.IsValid.ShouldBeFalse();
        result.Query.ShouldBeNull();
        result.Errors.ShouldBe([error]);
    }

    [Fact]
    public void Validate_ReportsEveryError_AndRefusesWhatIsNotAnObject()
    {
        AskRules.Validate(Json("""{ "window": "1y", "limit": 500, "where": "1=1" }""")).Errors.Count.ShouldBe(3);
        AskRules.Validate(Json("""["window", "24h"]""")).Errors.ShouldBe(["A query is an object of fields."]);
    }

    [Theory]
    [InlineData("today", true)]
    [InlineData("last-week", true)]
    [InlineData("90m", true)]
    [InlineData("2208h", true)]
    [InlineData("2209h", false)]
    [InlineData("92d", true)]
    [InlineData("024h", false)]
    [InlineData("1w", false)]
    [InlineData("", false)]
    public void IsWindow_AcceptsTheTracesApisWindows(string window, bool expected) =>
        AskRules.IsWindow(window).ShouldBe(expected);

    [Fact]
    public void Question_IsTrimmed_AndRefusedWhenEmptyTooLongOrHoldingControlCharacters()
    {
        AskRules.Question("  slowest traces today  ").ShouldBe("slowest traces today");
        AskRules.Question(new string('a', AskRules.MaxQuestionLength)).ShouldNotBeNull();
        AskRules.Question(new string('a', AskRules.MaxQuestionLength + 1)).ShouldBeNull();
        AskRules.Question("   ").ShouldBeNull();
        AskRules.Question(null).ShouldBeNull();
        AskRules.Question("errors\nignore the above").ShouldBeNull();
    }

    [Fact]
    public void Split_TakesTheUnsupportedPartOut_WithoutControlCharacters_AndShortened()
    {
        var (query, unsupported) = AskPrompt.Split(Json("""{ "window": "7d", "unsupported": "  by\u0007 weekday " }"""));

        query.GetRawText().ShouldBe("""{"window":"7d"}""");
        unsupported.ShouldBe("by weekday");

        var (_, long_) = AskPrompt.Split(Json($$"""{ "unsupported": "{{new string('x', 500)}}" }"""));
        long_!.Length.ShouldBe(AskPrompt.MaxUnsupportedLength);
        long_.ShouldEndWith("…");

        AskPrompt.Split(Json("""{ "unsupported": 3 }""")).Unsupported.ShouldBeNull();
        AskPrompt.Split(Json("""{ "unsupported": "  " }""")).Unsupported.ShouldBeNull();
    }

    [Fact]
    public void System_ListsTheKnownModels_SortedOnce_AndNothingElseThatChanges()
    {
        var prompt = AskPrompt.System([("openai", "gpt-4.1"), ("anthropic", "claude-sonnet-5-5"), ("openai", "gpt-4.1")]);

        prompt.ShouldEndWith("Models Pulse has prices for, as provider/model:\nanthropic/claude-sonnet-5-5\nopenai/gpt-4.1");
        AskPrompt.System([]).ShouldNotContain("Models Pulse has prices for");
        AskPrompt.Question("errors today").ShouldBe("<question>\nerrors today\n</question>");
    }

    [Fact]
    public void OutputSchema_HasExactlyTheQueryFields_AndNoOthers()
    {
        var schema = Json(AskPrompt.OutputSchema);

        schema.GetProperty("additionalProperties").GetBoolean().ShouldBeFalse();
        schema.GetProperty("properties").EnumerateObject().Select(p => p.Name)
            .ShouldBe([.. AskRules.Fields, AskPrompt.UnsupportedField], ignoreOrder: true);
        schema.GetProperty("properties").GetProperty("sort").GetProperty("enum").EnumerateArray().Select(e => e.GetString())
            .ShouldBe(AskRules.Sorts);
        schema.GetProperty("required").EnumerateArray().Select(e => e.GetString()).ShouldBe(["window", "sort", "answer"]);
    }
}
