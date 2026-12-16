using System.Text;

namespace Pulse.Llm.Tests;

public sealed class StreamDecoderTests
{
    [Fact]
    public void Server_sent_events_are_read_as_the_specification_describes()
    {
        var decoder = new SseDecoder();
        var chunks = new List<string>();
        const string events =
            "﻿: a comment\r\n" +
            "event: answer\r" +
            "data:{\"a\":\r\n" +
            "data: 1}\n\n" + // two data lines are one chunk
            "id: 7\nretry: 10\ndata\n\n" + // a data line without a value
            "data: not json\n\n" +
            "data: {\"b\":2}"; // no blank line before the end of the stream

        decoder.Feed(Encoding.UTF8.GetBytes(events), chunk => chunks.Add(chunk.ToJsonString()));
        chunks.ShouldBe(["""{"a":1}"""]);
        decoder.Complete(chunk => chunks.Add(chunk.ToJsonString()));

        chunks.ShouldBe(["""{"a":1}""", """{"b":2}"""]);
        decoder.Done.ShouldBeFalse();
    }

    [Fact]
    public void Done_is_the_end_of_an_openai_stream()
    {
        var decoder = new SseDecoder();

        decoder.Feed("data: [DONE]\n\n"u8, _ => throw new InvalidOperationException("[DONE] is not a chunk"));

        decoder.Done.ShouldBeTrue();
    }

    [Fact]
    public void An_event_too_large_to_keep_is_dropped_and_the_next_one_is_read()
    {
        var decoder = new SseDecoder();
        var chunks = new List<string>();

        decoder.Feed(Encoding.UTF8.GetBytes("data: \"" + new string('x', 8 * 1024 * 1024) + "\"\n\n"), chunk => chunks.Add(chunk.ToJsonString()));
        decoder.Feed("data: {\"c\":3}\n\n"u8, chunk => chunks.Add(chunk.ToJsonString()));

        chunks.ShouldBe(["""{"c":3}"""]);
    }

    [Fact]
    public void A_json_array_is_read_whole_at_the_end_and_a_single_object_counts_too()
    {
        var array = new JsonArrayDecoder();
        var single = new JsonArrayDecoder();
        var chunks = new List<string>();

        array.Feed("[{\"a\":1},"u8, chunk => chunks.Add(chunk.ToJsonString()));
        array.Feed("\r\n{\"b\":2}]"u8, chunk => chunks.Add(chunk.ToJsonString()));
        chunks.ShouldBeEmpty();
        array.Complete(chunk => chunks.Add(chunk.ToJsonString()));
        single.Feed("{\"c\":3}"u8, chunk => chunks.Add(chunk.ToJsonString()));
        single.Complete(chunk => chunks.Add(chunk.ToJsonString()));

        chunks.ShouldBe(["""{"a":1}""", """{"b":2}""", """{"c":3}"""]);
    }

    [Fact]
    public void A_json_array_too_large_to_keep_is_not_read()
    {
        var decoder = new JsonArrayDecoder();
        var chunks = new List<string>();

        decoder.Feed("[{\"a\":1},"u8, chunk => chunks.Add(chunk.ToJsonString()));
        decoder.Feed(new byte[16 * 1024 * 1024], chunk => chunks.Add(chunk.ToJsonString()));
        decoder.Feed("]"u8, chunk => chunks.Add(chunk.ToJsonString()));
        decoder.Complete(chunk => chunks.Add(chunk.ToJsonString()));

        chunks.ShouldBeEmpty();
    }
}
