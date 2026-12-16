using System.Text.Json;
using System.Text.Json.Nodes;

namespace Pulse.Llm.Tests;

public sealed class WireTests
{
    [Fact]
    public void Cut_never_splits_a_surrogate_pair()
    {
        Wire.Cut("ab😀cd", 3).ShouldBe("ab");
        Wire.Cut("ab😀cd", 4).ShouldBe("ab😀");
        Wire.Cut("abc", 5).ShouldBe("abc");
    }

    [Fact]
    public void Unpaired_surrogates_become_replacement_characters()
    {
        Wire.WellFormed("a\uD800b").ShouldBe("a�b");
        Wire.WellFormed("a\uDC00").ShouldBe("a�");
        Wire.WellFormed("ok 😀").ShouldBe("ok 😀");
    }

    [Fact]
    public void Text_loses_control_characters_and_empty_text_is_left_out()
    {
        Wire.Text(" answer\nthe\u0085ticket ", 256).ShouldBe("answer the ticket");
        Wire.Text("  \t ", 256).ShouldBeNull();
        Wire.Text(new string('x', 300), 256)!.Length.ShouldBe(256);
    }

    [Fact]
    public void Tokens_keep_printable_ascii_only()
    {
        Wire.Token(" gpt 5é ", 128).ShouldBe("gpt-5");
        Wire.Token("---", 64).ShouldBeNull();
        Wire.TokenCount(-1).ShouldBeNull();
        Wire.TokenCount(20_000_000).ShouldBe(10_000_000);
    }

    [Fact]
    public void Attributes_stay_within_64_values_and_16_KiB()
    {
        var many = Enumerable.Range(0, 70).Select(index => new KeyValuePair<string, object?>($"key{index}", (long)index));
        Wire.Attributes(many)!.Count.ShouldBe(64);

        var large = Enumerable.Range(0, 30).Select(index => new KeyValuePair<string, object?>($"key{index}", new string('x', 2000)));
        var kept = Wire.Attributes(large)!;
        kept.Count.ShouldBeLessThan(30);
        kept.ShouldAllBe(pair => ((string)pair.Value!).Length == 1024);

        Wire.Attributes([new("\n", "dropped"), new("nan", double.NaN), new("flag", true)])!
            .ShouldBe([new("nan", "NaN"), new("flag", true)]);
        Wire.Attributes([]).ShouldBeNull();
    }

    [Fact]
    public void Tags_are_distinct_and_at_most_twenty()
    {
        Wire.Tags(["a", "a", " b ", "", null])!.ShouldBe(["a", "b"]);
        Wire.Tags(Enumerable.Range(0, 30).Select(index => $"tag{index}"))!.Count.ShouldBe(20);
    }

    [Fact]
    public void Metadata_stays_within_8_KiB()
    {
        var metadata = Wire.Metadata([new("small", 1), new("big", new string('x', 9000)), new("after", "kept")])!;

        metadata.Select(pair => pair.Key).ShouldBe(["small", "after"]);
    }

    [Fact]
    public void Copies_never_follow_later_changes()
    {
        var messages = new List<Dictionary<string, object?>> { new() { ["role"] = "user", ["content"] = "hi" } };
        var copy = Wire.ToJson(new Dictionary<string, object?> { ["messages"] = messages });
        messages.Add(new Dictionary<string, object?> { ["role"] = "assistant" });

        copy!.ToJsonString().ShouldBe("""{"messages":[{"role":"user","content":"hi"}]}""");
    }

    [Fact]
    public void Copies_handle_what_json_cannot_carry()
    {
        var loop = new List<object?>();
        loop.Add(loop);
        Wire.ToJson(loop)!.ToJsonString().ShouldBe("""["[Circular]"]""");
        Wire.ToJson(new byte[3])!.GetValue<string>().ShouldBe("<3 bytes>");
        Wire.ToJson(double.PositiveInfinity)!.GetValue<string>().ShouldBe("Infinity");
        Wire.ToJson(new InvalidOperationException("no"))!.ToJsonString().ShouldBe("""{"name":"InvalidOperationException","message":"no"}""");
        Wire.ToJson(new DateTimeOffset(2026, 12, 16, 10, 0, 0, TimeSpan.Zero))!.GetValue<string>().ShouldBe("2026-12-16T10:00:00.0000000+00:00");
        Wire.ToJson(PulseSpanKind.Tool)!.GetValue<string>().ShouldBe("Tool");
    }

    [Fact]
    public void Deep_nesting_is_cut_off_twenty_levels_down()
    {
        JsonNode node = "bottom";
        for (var level = 0; level < 25; level++)
        {
            node = new JsonArray(node);
        }

        var copy = Wire.ToJson(node)!;
        var depth = 0;
        while (copy is JsonArray array)
        {
            copy = array[0]!;
            depth++;
        }

        depth.ShouldBe(20);
        copy.GetValue<string>().ShouldBe("…");
    }

    [Fact]
    public void Objects_are_copied_through_their_public_properties()
    {
        var copy = Wire.ToJson(new Message("user", "Where is my order?"))!;

        copy.ToJsonString().ShouldBe("""{"Role":"user","Content":"Where is my order?"}""");
    }

    [Fact]
    public void Json_elements_and_documents_are_copied()
    {
        var document = JsonDocument.Parse("""{"a":[1,"x\ud800"],"\udc00":true}""");

        var copy = Wire.ToJson(document)!.AsObject();
        // GetProperty itself throws on the unpaired key, so the first property is taken by position.
        var part = Wire.ToJson(document.RootElement.EnumerateObject().First().Value)!.AsArray();
        document.Dispose();

        copy["a"]![0]!.GetValue<long>().ShouldBe(1);
        copy["a"]![1]!.GetValue<string>().ShouldBe("x�");
        copy["�"]!.GetValue<bool>().ShouldBeTrue();
        part.Count.ShouldBe(2);
    }

    [Fact]
    public void Parsed_nodes_with_unpaired_surrogates_are_copied()
    {
        var copy = Wire.ToJson(JsonNode.Parse("""{"text":"a\ud800b","ok":"😀"}"""))!;

        copy["text"]!.GetValue<string>().ShouldBe("a�b");
        copy["ok"]!.GetValue<string>().ShouldBe("😀");
    }

    [Fact]
    public void Unescape_reads_every_json_escape()
    {
        Wire.Unescape("""  "tab\there \"q\" \/ é\udc00" : 1""").ShouldBe("tab\there \"q\" / é�");
        Wire.Unescape("no quote").ShouldBe("");
    }

    [Fact]
    public void Content_over_32_KiB_becomes_a_marker_with_a_preview()
    {
        var counts = new Dictionary<string, object?>();
        var content = Wire.Content(Wire.ToJson(new string('x', 40_000)), null, counts)!.AsObject();

        content["pulseTruncated"]!.GetValue<bool>().ShouldBeTrue();
        content["originalBytes"]!.GetValue<int>().ShouldBe(40_002);
        content["preview"]!.GetValue<string>().Length.ShouldBe(1024);
    }

    [Fact]
    public void Small_content_is_kept_as_it_is()
    {
        var copy = Wire.ToJson(new Dictionary<string, object?> { ["q"] = "hi" });

        Wire.Content(copy, null, new Dictionary<string, object?>()).ShouldBeSameAs(copy);
    }

    private sealed record Message(string Role, string Content);
}
