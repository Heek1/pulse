using System.Text.Json;
using Pulse.Core.Prompts;

namespace Pulse.UnitTests.Core;

public sealed class PromptRefTests
{
    private static JsonElement Attributes(string json) => JsonElement.Parse(json);

    [Fact]
    public void From_ReadsTheNameAndVersion()
    {
        var prompt = PromptRef.From(Attributes("""{"gen_ai.prompt.name": "answer_ticket", "gen_ai.prompt.version": "v4"}"""));

        prompt.ShouldBe(new PromptRef("answer_ticket", "v4"));
    }

    [Fact]
    public void From_StoresAWholeNumberVersionAsItsDigits()
    {
        PromptRef.From(Attributes("""{"gen_ai.prompt.name": "answer_ticket", "gen_ai.prompt.version": 12}"""))
            .ShouldBe(new PromptRef("answer_ticket", "12"));
    }

    [Fact]
    public void From_TrimsBothLabels()
    {
        PromptRef.From(Attributes("""{"gen_ai.prompt.name": "  answer_ticket ", "gen_ai.prompt.version": " 2026-12-18 "}"""))
            .ShouldBe(new PromptRef("answer_ticket", "2026-12-18"));
    }

    [Fact]
    public void From_KeepsANameWithoutAVersion()
    {
        PromptRef.From(Attributes("""{"gen_ai.prompt.name": "classify_ticket"}"""))
            .ShouldBe(new PromptRef("classify_ticket", null));
    }

    [Theory]
    [InlineData("""{"gen_ai.prompt.name": "answer_ticket", "gen_ai.prompt.version": ""}""")]
    [InlineData("""{"gen_ai.prompt.name": "answer_ticket", "gen_ai.prompt.version": 1.5}""")]
    [InlineData("""{"gen_ai.prompt.name": "answer_ticket", "gen_ai.prompt.version": -3}""")]
    [InlineData("""{"gen_ai.prompt.name": "answer_ticket", "gen_ai.prompt.version": true}""")]
    [InlineData("""{"gen_ai.prompt.name": "answer_ticket", "gen_ai.prompt.version": "line\nbreak"}""")]
    public void From_IgnoresAVersionThatIsNotALabel(string attributes)
    {
        PromptRef.From(Attributes(attributes)).ShouldBe(new PromptRef("answer_ticket", null));
    }

    [Fact]
    public void From_IgnoresAVersionLongerThanItsLimit()
    {
        var version = new string('v', PromptRef.MaxVersionLength + 1);

        PromptRef.From(Attributes($$"""{"gen_ai.prompt.name": "answer_ticket", "gen_ai.prompt.version": "{{version}}"}"""))
            .ShouldBe(new PromptRef("answer_ticket", null));
    }

    [Theory]
    [InlineData("""{"gen_ai.prompt.version": "4"}""")]
    [InlineData("""{"gen_ai.prompt.name": "", "gen_ai.prompt.version": "4"}""")]
    [InlineData("""{"gen_ai.prompt.name": "   "}""")]
    [InlineData("""{"gen_ai.prompt.name": 7}""")]
    [InlineData("""{"gen_ai.prompt.name": "tab\there"}""")]
    [InlineData("""{"gen_ai.prompt.name": null}""")]
    [InlineData("""{}""")]
    [InlineData("""[]""")]
    public void From_FindsNoPromptWithoutAUsableName(string attributes)
    {
        PromptRef.From(Attributes(attributes)).ShouldBeNull();
    }

    [Fact]
    public void From_FindsNoPromptWhenTheNameIsTooLong()
    {
        var name = new string('n', PromptRef.MaxNameLength + 1);

        PromptRef.From(Attributes($$"""{"gen_ai.prompt.name": "{{name}}"}""")).ShouldBeNull();
        PromptRef.From(Attributes($$"""{"gen_ai.prompt.name": "{{name[1..]}}"}""")).ShouldNotBeNull();
    }

    [Fact]
    public void From_FindsNoPromptWithoutAttributes()
    {
        PromptRef.From(null).ShouldBeNull();
    }
}
