using System.Buffers;
using System.Text;
using System.Text.Json.Nodes;

namespace Pulse.Llm;

/// <summary>Turns the bytes of a streamed response into the JSON chunks it carries.</summary>
internal interface IChunkDecoder
{
    /// <summary>Whether the stream said it was done, such as with <c>data: [DONE]</c>.</summary>
    bool Done { get; }

    void Feed(ReadOnlySpan<byte> bytes, Action<JsonNode> emit);

    /// <summary>The end of the stream: whatever is still pending.</summary>
    void Complete(Action<JsonNode> emit);
}

/// <summary>
/// Server-sent events, as OpenAI, Anthropic and Gemini (<c>alt=sse</c>) stream them: each
/// event's <c>data</c> lines are one JSON chunk. Comments, other fields and data that is
/// not JSON are skipped.
/// </summary>
internal sealed class SseDecoder : IChunkDecoder
{
    /// <summary>A longer line or event is dropped rather than kept in memory.</summary>
    private const int MaxEventBytes = 8 * 1024 * 1024;

    private readonly ArrayBufferWriter<byte> _line = new();
    private readonly StringBuilder _data = new();
    private bool _hasData;
    private bool _overflow;
    private bool _afterCarriageReturn;
    private bool _started;

    public bool Done { get; private set; }

    public void Feed(ReadOnlySpan<byte> bytes, Action<JsonNode> emit)
    {
        if (!_started)
        {
            _started = true;
            if (bytes.StartsWith("﻿"u8))
            {
                bytes = bytes[3..];
            }
        }

        while (!bytes.IsEmpty)
        {
            if (_afterCarriageReturn)
            {
                _afterCarriageReturn = false;
                if (bytes[0] == (byte)'\n')
                {
                    bytes = bytes[1..]; // the second half of \r\n
                    continue;
                }
            }

            var end = bytes.IndexOfAny((byte)'\r', (byte)'\n');
            if (end < 0)
            {
                Append(bytes);
                return;
            }

            Append(bytes[..end]);
            _afterCarriageReturn = bytes[end] == (byte)'\r';
            bytes = bytes[(end + 1)..];
            Line(emit);
        }
    }

    public void Complete(Action<JsonNode> emit)
    {
        if (_line.WrittenCount > 0)
        {
            Line(emit);
        }

        Dispatch(emit);
    }

    private void Append(ReadOnlySpan<byte> bytes)
    {
        if (_line.WrittenCount + bytes.Length > MaxEventBytes)
        {
            _overflow = true;
            _line.ResetWrittenCount();
            return;
        }

        if (!_overflow)
        {
            _line.Write(bytes);
        }
    }

    private void Line(Action<JsonNode> emit)
    {
        var line = _line.WrittenSpan;
        try
        {
            if (_overflow)
            {
                _overflow = false;
                Reset(); // the event lost a line, so it is dropped
                return;
            }

            if (line.IsEmpty)
            {
                Dispatch(emit);
                return;
            }

            var colon = line.IndexOf((byte)':');
            var field = colon < 0 ? line : line[..colon];
            if (!field.SequenceEqual("data"u8))
            {
                return; // a comment (": ping"), event:, id: or retry:
            }

            var value = colon < 0 ? [] : line[(colon + 1)..];
            if (!value.IsEmpty && value[0] == (byte)' ')
            {
                value = value[1..];
            }

            if (_data.Length + value.Length > MaxEventBytes)
            {
                Reset();
                return;
            }

            if (_hasData)
            {
                _data.Append('\n');
            }

            _data.Append(Encoding.UTF8.GetString(value));
            _hasData = true;
        }
        finally
        {
            _line.ResetWrittenCount();
        }
    }

    private void Dispatch(Action<JsonNode> emit)
    {
        if (!_hasData)
        {
            return;
        }

        var data = _data.ToString();
        Reset();
        if (data == "[DONE]")
        {
            Done = true;
            return;
        }

        if (Fields.Parse(Encoding.UTF8.GetBytes(data)) is { } chunk)
        {
            emit(chunk);
        }
    }

    private void Reset()
    {
        _data.Clear();
        _hasData = false;
    }
}

/// <summary>
/// Gemini's <c>streamGenerateContent</c> without <c>alt=sse</c>: one JSON array, read
/// whole at the end of the stream.
/// </summary>
internal sealed class JsonArrayDecoder : IChunkDecoder
{
    private const int MaxBytes = 16 * 1024 * 1024;

    private readonly ArrayBufferWriter<byte> _buffer = new();
    private bool _overflow;

    public bool Done => false;

    public void Feed(ReadOnlySpan<byte> bytes, Action<JsonNode> emit)
    {
        if (_overflow)
        {
            return;
        }

        if (_buffer.WrittenCount + bytes.Length > MaxBytes)
        {
            _overflow = true;
            _buffer.Clear();
            return;
        }

        _buffer.Write(bytes);
    }

    public void Complete(Action<JsonNode> emit)
    {
        switch (_overflow ? null : Fields.Parse(_buffer.WrittenSpan))
        {
            case JsonArray chunks:
                foreach (var chunk in chunks.OfType<JsonNode>())
                {
                    emit(chunk);
                }

                break;
            case JsonObject chunk:
                emit(chunk);
                break;
        }
    }
}
