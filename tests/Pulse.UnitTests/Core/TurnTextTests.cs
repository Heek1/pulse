using System.Text.Json;
using Pulse.Core.Query;

namespace Pulse.UnitTests.Core;

public sealed class TurnTextTests
{
    [Theory]
    [InlineData("""  "  Where is my order? "  """, "Where is my order?")]
    [InlineData("""{"messages":[{"role":"system","content":"Be brief."},{"role":"user","content":"Hi"},{"role":"assistant","content":"Hello"},{"role":"user","content":"Where is it?"}]}""", "Where is it?")]
    [InlineData("""[{"role":"user","content":[{"type":"text","text":"Order"},{"type":"image_url","image_url":{}},{"type":"text","text":"42"}]}]""", "Order\n42")]
    [InlineData("""{"instructions":"Be brief.","input":"Where is it?"}""", "Where is it?")]
    [InlineData("""{"contents":[{"parts":[{"text":"Where is it?"}]}]}""", "Where is it?")]
    [InlineData("""{"contents":[{"role":"user","parts":[{"text":"Where?"}]},{"role":"model","parts":[{"text":"Here."}]}]}""", "Where?")]
    [InlineData("""{"role":"user","content":"Where is it?"}""", "Where is it?")]
    [InlineData("""{"ticket":"Where is it?"}""", "Where is it?")] // what a function with one text argument records
    public void Asked_IsTheUsersLastWords(string input, string expected) => Asked(input).ShouldBe(expected);

    [Fact]
    public void Asked_SkipsToolResults_WhichAnthropicSendsAsTheUser() =>
        Asked("""
            {"messages":[
              {"role":"user","content":"Where is my order?"},
              {"role":"assistant","content":[{"type":"tool_use","id":"t1","name":"check_order","input":{}}]},
              {"role":"user","content":[{"type":"tool_result","tool_use_id":"t1","content":"in transit"}]}
            ]}
            """).ShouldBe("Where is my order?");

    [Theory]
    [InlineData("null")]
    [InlineData("42")]
    [InlineData("\"  \"")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"question":"Where is it?","locale":"en"}""")] // which one did the user write?
    [InlineData("""{"order":42}""")]
    [InlineData("""{"pulseTruncated":true,"originalBytes":40000,"preview":"{\"messages\":["}""")]
    [InlineData("""{"messages":[{"role":"system","content":"Be brief."},{"role":"assistant","content":"Hello"}]}""")]
    [InlineData("""[{"type":"function_call_output","call_id":"c1","output":"in transit"}]""")]
    public void Asked_IsNullWithoutPlainText(string input) => Asked(input).ShouldBeNull();

    [Theory]
    [InlineData("\"It ships tomorrow.\"", "It ships tomorrow.")]
    [InlineData("""{"role":"assistant","content":"It ships tomorrow."}""", "It ships tomorrow.")]
    [InlineData("""{"content":[{"type":"thinking","thinking":"hm"},{"type":"text","text":"It ships tomorrow."}]}""", "It ships tomorrow.")]
    [InlineData("""{"status":"answered"}""", null)]
    [InlineData("""{"tool_calls":[{"name":"check_order"}]}""", null)]
    public void Answered_IsTheReply(string output, string? expected)
    {
        using var json = JsonDocument.Parse(output);
        TurnText.Answered(json.RootElement).ShouldBe(expected);
    }

    [Fact]
    public void NothingRecorded_ReadsAsNull()
    {
        TurnText.Asked(null).ShouldBeNull();
        TurnText.Answered(null).ShouldBeNull();
    }

    [Fact]
    public void LongText_IsCutWithoutSplittingACharacter()
    {
        Asked(JsonSerializer.Serialize(new string('a', 2_000))).ShouldBe(new string('a', 2_000));
        Asked(JsonSerializer.Serialize(new string('a', 2_001))).ShouldBe(new string('a', 1_999) + "…");
        // The 1,999th and 2,000th units are one character; neither half is kept.
        Asked(JsonSerializer.Serialize(new string('a', 1_998) + "🌧🌧")).ShouldBe(new string('a', 1_998) + "…");
    }

    private static string? Asked(string input)
    {
        using var json = JsonDocument.Parse(input);
        return TurnText.Asked(json.RootElement);
    }
}
