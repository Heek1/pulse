using System.Text.Json;
using Pulse.Core.Replay;

namespace Pulse.UnitTests.Core;

public sealed class ReplayPromptsTests
{
    private static ReplayPromptReading Read(string json)
    {
        using var document = JsonDocument.Parse(json);
        return ReplayPrompts.Read(document.RootElement.Clone());
    }

    /// <summary>The prompt read from the JSON, written as "system | role: text | ...", with "-" for no system.</summary>
    private static string Prompt(string json)
    {
        var reading = Read(json);
        reading.Problem.ShouldBeNull();
        var prompt = reading.Prompt.ShouldNotBeNull();
        return string.Join(" | ", [prompt.System ?? "-", .. prompt.Messages.Select(m => $"{m.Role}: {m.Text}")]);
    }

    [Fact]
    public void OpenAiChatMessages_KeepTheirSystemAndTurns() =>
        Prompt("""
            {"messages":[
              {"role":"system","content":"Be brief."},
              {"role":"developer","content":"Use British spelling."},
              {"role":"user","content":"Where is my order?"},
              {"role":"assistant","content":"Which one?"},
              {"role":"user","content":[{"type":"text","text":"Number"},{"type":"text","text":"42"}]}
            ]}
            """).ShouldBe("Be brief.\n\nUse British spelling. | user: Where is my order? | assistant: Which one? | user: Number\n42");

    [Fact]
    public void AnthropicMessages_ReadSystemBlocks_AndSkipThinking() =>
        Prompt("""
            {"system":[{"type":"text","text":"You are a support agent."}],
             "messages":[
               {"role":"user","content":"Hi"},
               {"role":"assistant","content":[{"type":"thinking","thinking":"..."},{"type":"text","text":"Hello!"}]},
               {"role":"user","content":[{"type":"text","text":"Refund please"}]}
             ]}
            """).ShouldBe("You are a support agent. | user: Hi | assistant: Hello! | user: Refund please");

    [Fact]
    public void OpenAiResponses_ReadInstructionsAndInput()
    {
        Prompt("""{"instructions":"Be brief.","input":"Where is my order?"}""")
            .ShouldBe("Be brief. | user: Where is my order?");
        Prompt("""{"input":[{"type":"message","role":"user","content":[{"type":"input_text","text":"Hi"}]}]}""")
            .ShouldBe("- | user: Hi");
    }

    [Fact]
    public void GeminiContents_ReadModelTurnsAsTheAssistant() =>
        Prompt("""
            {"system":"Answer in French.",
             "contents":[{"role":"user","parts":[{"text":"Hi"}]},{"role":"model","parts":[{"text":"Bonjour"}]},{"role":"user","parts":[{"text":"Order 42?"}]}]}
            """).ShouldBe("Answer in French. | user: Hi | assistant: Bonjour | user: Order 42?");

    [Fact]
    public void OpenTelemetryGenAiMessages_ReadTheirParts()
    {
        Prompt("""
            {"system_instructions":[{"type":"text","content":"Be brief."}],
             "messages":[{"role":"user","parts":[{"type":"text","content":"Where is my order?"}]}]}
            """).ShouldBe("Be brief. | user: Where is my order?");
        Prompt("""[{"role":"user","parts":[{"type":"text","content":"Hi"}]}]""").ShouldBe("- | user: Hi");
    }

    [Fact]
    public void APlainString_IsOneUserTurn() =>
        Prompt("\"Summarise this ticket.\"").ShouldBe("- | user: Summarise this ticket.");

    [Theory]
    [InlineData("""{"pulseTruncated":true,"originalBytes":90000,"preview":"{\"messages\""}""", ReplayPrompts.Truncated)]
    [InlineData("""{"messages":[{"role":"user","content":[{"type":"image_url","image_url":{"url":"https://example.com/a.png"}}]}]}""", ReplayPrompts.Media)]
    [InlineData("""{"messages":[{"role":"user","content":[{"type":"image","source":{"type":"base64","data":"AA=="}}]}]}""", ReplayPrompts.Media)]
    [InlineData("""{"contents":[{"role":"user","parts":[{"inline_data":{"mime_type":"image/png","data":"AA=="}}]}]}""", ReplayPrompts.Media)]
    [InlineData("""{"messages":[{"role":"user","content":"Weather?"},{"role":"assistant","content":null,"tool_calls":[{"id":"1"}]},{"role":"tool","content":"Sunny"}]}""", ReplayPrompts.Tools)]
    [InlineData("""{"messages":[{"role":"user","content":[{"type":"tool_result","tool_use_id":"1","content":"Sunny"}]}]}""", ReplayPrompts.Tools)]
    [InlineData("""{"input":[{"type":"function_call_output","call_id":"1","output":"Sunny"}]}""", ReplayPrompts.Tools)]
    [InlineData("""{"contents":[{"role":"user","parts":[{"functionResponse":{"name":"weather"}}]}]}""", ReplayPrompts.Tools)]
    [InlineData("""{"messages":[{"role":"user","content":"Hi"},{"role":"assistant","content":"Hello"}]}""", ReplayPrompts.NoUserTurn)]
    [InlineData("""{"query":"refunds"}""", ReplayPrompts.Unrecognized)]
    [InlineData("""{"messages":[{"role":"critic","content":"Hi"}]}""", ReplayPrompts.Unrecognized)]
    [InlineData("""{"messages":[]}""", ReplayPrompts.NoPrompt)]
    [InlineData("42", ReplayPrompts.Unrecognized)]
    public void WhatReplayCannotSend_IsExplained(string json, string problem)
    {
        var reading = Read(json);

        reading.Prompt.ShouldBeNull();
        reading.Problem.ShouldBe(problem);
    }

    [Fact]
    public void NoInput_IsExplained()
    {
        ReplayPrompts.Read(null).Problem.ShouldBe(ReplayPrompts.NoPrompt);
        Read("null").Problem.ShouldBe(ReplayPrompts.NoPrompt);
    }

    [Fact]
    public void APromptOverTheLimits_IsRefused()
    {
        var turns = string.Join(",", Enumerable.Repeat("""{"role":"user","content":"Hi"}""", ReplayPrompts.MaxMessages + 1));
        Read($$"""{"messages":[{{turns}}]}""").Problem.ShouldBe(ReplayPrompts.TooLong);

        var text = new string('a', ReplayPrompts.MaxLength + 1);
        Read($$"""{"messages":[{"role":"user","content":"{{text}}"}]}""").Problem.ShouldBe(ReplayPrompts.TooLong);
    }

    [Theory]
    [InlineData("\"It ships tomorrow.\"", "It ships tomorrow.")]
    [InlineData("""{"role":"assistant","content":"It ships tomorrow."}""", "It ships tomorrow.")]
    [InlineData("""[{"role":"assistant","content":"First"},{"role":"assistant","content":"Second"}]""", "First")]
    [InlineData("""[{"role":"assistant","parts":[{"type":"text","content":"It ships"},{"type":"text","content":"tomorrow."}]}]""", "It ships\ntomorrow.")]
    [InlineData("""{"role":"assistant","content":null,"tool_calls":[{"id":"1"}]}""", null)]
    [InlineData("""{"pulseTruncated":true,"originalBytes":90000,"preview":"..."}""", null)]
    public void OutputText_ReadsTheRecordedAnswer(string json, string? text)
    {
        using var document = JsonDocument.Parse(json);

        ReplayPrompts.OutputText(document.RootElement.Clone()).ShouldBe(text);
    }

    [Theory]
    [InlineData("""{"gen_ai.request.max_tokens":256}""", 256)]
    [InlineData("""{"gen_ai.request.max_tokens":100000}""", ReplayRules.MaxTokens)]
    [InlineData("""{"gen_ai.request.max_tokens":0}""", ReplayRules.DefaultMaxTokens)]
    [InlineData("""{"gen_ai.request.max_tokens":"256"}""", ReplayRules.DefaultMaxTokens)]
    [InlineData("""{"temperature":0.2}""", ReplayRules.DefaultMaxTokens)]
    public void TheTokenLimit_IsTheRecordedOne_HeldToTheCap(string json, int expected)
    {
        using var document = JsonDocument.Parse(json);

        ReplayRules.RecordedMaxTokens(document.RootElement.Clone()).ShouldBe(expected);
    }

    [Fact]
    public void AnEditedPrompt_IsCheckedTurnByTurn()
    {
        var edited = ReplayRules.Edited("  ", [new ReplayTurn("user", "Hi"), new ReplayTurn("assistant", "Hello"), new ReplayTurn("user", "Refund")]);
        edited.Prompt.ShouldNotBeNull().System.ShouldBeNull();
        edited.Prompt.Messages.Count.ShouldBe(3);

        ReplayRules.Edited(null, [new ReplayTurn("system", "x")]).Problem.ShouldBe("Each turn is from the user or the assistant.");
        ReplayRules.Edited(null, [new ReplayTurn("user", "")]).Problem.ShouldBe("Each turn needs some text.");
        ReplayRules.Edited(null, [new ReplayTurn("user", "Hi"), new ReplayTurn("assistant", "Hello")]).Problem.ShouldBe(ReplayPrompts.NoUserTurn);
        ReplayRules.Edited("Be brief.", []).Problem.ShouldBe(ReplayPrompts.NoUserTurn);
    }
}
