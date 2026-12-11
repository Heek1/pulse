from __future__ import annotations

from types import SimpleNamespace
from typing import Any

import pulse

from .conftest import FakeTransport, sent
from .fakes import Anthropic, AsyncAnthropic, AsyncStream, Gemini, Stream, load, load_events, run

QUESTION = [{"role": "user", "content": "Where is my order A-1?"}]


# -- Anthropic -----------------------------------------------------------------------------------


def claude(endpoint: str, kwargs: dict[str, Any]) -> Any:
    if kwargs.get("stream") is True:
        return Stream(load_events("anthropic_stream.jsonl"))
    return load("anthropic_message_tools.json" if "tools" in kwargs else "anthropic_message.json")


def test_an_anthropic_message_becomes_an_llm_span(transport: FakeTransport) -> None:
    client = pulse.wrap(Anthropic(claude))

    message = client.messages.create(
        model="claude-opus-5-5", system="You are a support agent.", messages=QUESTION, max_tokens=512, top_k=40
    )

    assert message.content[0].text == "Your order shipped yesterday."
    (span,) = sent(transport)
    assert span["name"] == "chat claude-opus-5-5"
    assert span["provider"] == "anthropic"
    assert span["model"] == "claude-opus-5-5"
    assert (span["inputTokens"], span["outputTokens"]) == (1225, 9)  # 25 uncached + 1,200 read from the cache
    assert span["input"] == {"system": "You are a support agent.", "messages": QUESTION}
    assert span["output"] == {"role": "assistant", "content": "Your order shipped yesterday."}
    assert span["attributes"] == {
        "gen_ai.request.top_k": 40,
        "gen_ai.request.max_tokens": 512,
        "gen_ai.response.id": "msg_01XFDUDYJgAACzvnptvVoYEL",
        "gen_ai.usage.cache_read.input_tokens": 1200,
        "gen_ai.usage.cache_creation.input_tokens": 0,
        "gen_ai.response.finish_reasons": "end_turn",
    }


def test_anthropic_cache_writes_count_as_input_with_their_lifetime(transport: FakeTransport) -> None:
    def written(endpoint: str, kwargs: dict[str, Any]) -> Any:
        message = load("anthropic_message.json")
        message.usage = SimpleNamespace(
            input_tokens=20,
            cache_read_input_tokens=0,
            cache_creation_input_tokens=3000,
            cache_creation=SimpleNamespace(ephemeral_5m_input_tokens=1000, ephemeral_1h_input_tokens=2000),
            output_tokens=9,
        )
        return message

    pulse.wrap(Anthropic(written)).messages.create(model="claude-opus-5-5", messages=QUESTION, max_tokens=512)

    (span,) = sent(transport)
    assert span["inputTokens"] == 3020
    attributes = span["attributes"]
    assert attributes["gen_ai.usage.cache_read.input_tokens"] == 0
    assert attributes["gen_ai.usage.cache_creation.input_tokens"] == 3000
    assert attributes["pulse.usage.cache_creation.long_input_tokens"] == 2000


def test_anthropic_tool_use_is_recorded(transport: FakeTransport) -> None:
    client = pulse.wrap(Anthropic(claude))

    client.messages.create(model="claude-sonnet-5-5", messages=QUESTION, max_tokens=512, tools=[{"name": "get_order"}])

    (span,) = sent(transport)
    assert span["output"] == {
        "role": "assistant",
        "content": "Let me check that order.",
        "tool_calls": [{"id": "toolu_01A09q90qw90lq917835lq9", "name": "get_order", "arguments": {"order_id": "A-1"}}],
    }
    assert span["attributes"]["gen_ai.response.finish_reasons"] == "tool_use"


def test_an_anthropic_stream_is_reassembled(transport: FakeTransport) -> None:
    client = pulse.wrap(Anthropic(claude))

    events = [event.type for event in client.messages.create(model="claude-opus-5-5", messages=QUESTION, stream=True)]

    assert events[0] == "message_start"
    assert events[-1] == "message_stop"
    (span,) = sent(transport)
    assert (span["inputTokens"], span["outputTokens"]) == (472, 89)
    assert span["output"] == {
        "role": "assistant",
        "content": "Let me check.",
        "tool_calls": [{"id": "toolu_01T1x1fJ34qAmk2tNTrN7Up6", "name": "get_order", "arguments": {"order_id": "A-1"}}],
    }
    assert span["attributes"]["gen_ai.response.finish_reasons"] == "tool_use"


def test_unparseable_streamed_tool_arguments_are_kept_as_text(transport: FakeTransport) -> None:
    events = [event for event in load_events("anthropic_stream.jsonl") if event.type != "message_delta"]
    events[9].delta.partial_json = '"A-1"'  # the closing brace never arrives
    client = pulse.wrap(Anthropic(lambda *_: Stream(events)))

    for _ in client.messages.create(model="claude-opus-5-5", messages=QUESTION, stream=True):
        pass

    (span,) = sent(transport)
    assert span["output"]["tool_calls"][0]["arguments"] == '{"order_id": "A-1"'
    assert span["outputTokens"] == 2  # only message_start's count arrived


def test_async_anthropic_streams_are_recorded(transport: FakeTransport) -> None:
    client = pulse.wrap(AsyncAnthropic(lambda *_: AsyncStream(load_events("anthropic_stream.jsonl"))))

    async def main() -> int:
        stream = await client.messages.create(model="claude-opus-5-5", messages=QUESTION, stream=True)
        count = len([event async for event in stream])
        await stream.close()
        return count

    assert run(main()) == 13
    (span,) = sent(transport)
    assert span["outputTokens"] == 89
    assert "pulse.stream.incomplete" not in span["attributes"]


# -- Google Gen AI -------------------------------------------------------------------------------


def gemini(endpoint: str, kwargs: dict[str, Any]) -> Any:
    if endpoint == "generate_content_stream":
        return load_events("gemini_stream.jsonl")
    return load("gemini_response.json")


def test_a_gemini_call_becomes_an_llm_span(transport: FakeTransport) -> None:
    client = pulse.wrap(Gemini(gemini))
    config = {"system_instruction": "You are a support agent.", "temperature": 0.1, "max_output_tokens": 256}

    response = client.models.generate_content(model="gemini-2.5-flash", contents="Where is order A-1?", config=config)

    assert response.usage_metadata.prompt_token_count == 12
    (span,) = sent(transport)
    assert span["name"] == "generate_content gemini-2.5-flash"
    assert span["provider"] == "google"
    assert span["model"] == "gemini-2.5-flash"
    assert (span["inputTokens"], span["outputTokens"]) == (12, 27)  # thinking tokens are billed as output
    assert span["input"] == {"system": "You are a support agent.", "contents": "Where is order A-1?"}
    assert span["output"] == {"role": "assistant", "content": "Your order shipped yesterday."}  # thoughts left out
    assert span["attributes"] == {
        "gen_ai.request.temperature": 0.1,
        "gen_ai.request.max_tokens": 256,
        "gen_ai.response.model": "gemini-2.5-flash",
        "gen_ai.response.id": "cjN0aWZhb3Jkc2V4YW1wbGU",
        "pulse.usage.reasoning_tokens": 20,
        "gen_ai.response.finish_reasons": "STOP",
    }


def test_gemini_cached_content_is_recorded_as_a_cache_read(transport: FakeTransport) -> None:
    def cached(endpoint: str, kwargs: dict[str, Any]) -> Any:
        response = load("gemini_response.json")
        response.usage_metadata.cached_content_token_count = 8
        return response

    pulse.wrap(Gemini(cached)).models.generate_content(model="gemini-2.5-flash", contents="Where is order A-1?")

    (span,) = sent(transport)
    assert span["inputTokens"] == 12  # Google's prompt count already holds the cached tokens
    assert span["attributes"]["gen_ai.usage.cache_read.input_tokens"] == 8


def test_a_gemini_stream_is_reassembled(transport: FakeTransport) -> None:
    client = pulse.wrap(Gemini(gemini))

    chunks = list(client.models.generate_content_stream(model="gemini-2.5-flash", contents="Where is order A-1?"))

    assert len(chunks) == 3
    (span,) = sent(transport)
    assert (span["inputTokens"], span["outputTokens"]) == (12, 12)
    assert span["output"] == {
        "role": "assistant",
        "content": "Your order shipped.",
        "tool_calls": [{"id": None, "name": "get_order", "arguments": {"order_id": "A-1"}}],
    }
    assert span["attributes"]["gen_ai.response.finish_reasons"] == "STOP"


def test_gemini_async_calls_and_streams_are_recorded(transport: FakeTransport) -> None:
    client = pulse.wrap(Gemini(gemini))

    async def main() -> str:
        response = await client.aio.models.generate_content(model="gemini-2.5-flash", contents="Hi")
        stream = await client.aio.models.generate_content_stream(model="gemini-2.5-flash", contents="Hi")
        async for _ in stream:
            pass
        return str(response.model_version)

    assert run(main()) == "gemini-2.5-flash"
    plain, streamed = sent(transport)
    assert plain["outputTokens"] == 27
    assert streamed["outputTokens"] == 12
    assert streamed["attributes"]["pulse.stream"] is True
