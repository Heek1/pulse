from __future__ import annotations

from types import SimpleNamespace
from typing import Any

import pytest

import pulse

from .conftest import FakeTransport, sent
from .fakes import AsyncOpenAI, AsyncStream, OpenAI, Stream, load, load_events, run

QUESTION = [{"role": "user", "content": "Where is my order A-1?"}]


def answer(endpoint: str, kwargs: dict[str, Any]) -> Any:
    streaming = kwargs.get("stream") is True
    if endpoint == "chat.completions":
        tools = "tools" in kwargs
        if streaming:
            return Stream(load_events("openai_chat_stream_tools.jsonl" if tools else "openai_chat_stream.jsonl"))
        return load("openai_chat_tools.json" if tools else "openai_chat.json")
    if endpoint == "responses":
        return Stream(load_events("openai_response_stream.jsonl")) if streaming else load("openai_response.json")
    return load("openai_embeddings.json")


def async_answer(endpoint: str, kwargs: dict[str, Any]) -> Any:
    result = answer(endpoint, kwargs)
    return AsyncStream(result._items) if isinstance(result, Stream) else result


def test_a_chat_completion_becomes_an_llm_span(transport: FakeTransport) -> None:
    client = pulse.wrap(OpenAI(answer))

    with pulse.trace("support") as root:
        response = client.chat.completions.create(model="gpt-4.1-mini", messages=QUESTION, temperature=0.2)

    assert response.choices[0].message.content == "Your order shipped yesterday."
    spans = {span["name"]: span for span in sent(transport)}
    llm = spans["chat gpt-4.1-mini"]
    assert llm["kind"] == "llm"
    assert llm["parentSpanId"] == root.span_id
    assert llm["provider"] == "openai"
    assert llm["model"] == "gpt-4.1-mini-2025-04-14"
    assert (llm["inputTokens"], llm["outputTokens"]) == (19, 6)
    assert llm["input"] == {"messages": QUESTION}
    assert llm["output"] == {"role": "assistant", "content": "Your order shipped yesterday."}
    assert llm["attributes"] == {
        "gen_ai.request.temperature": 0.2,
        "gen_ai.response.id": "chatcmpl-Bx1aQ2c3d4e5f6g7h8i9j0",
        "gen_ai.usage.cache_read.input_tokens": 0,
        "pulse.usage.reasoning_tokens": 0,
        "gen_ai.response.finish_reasons": "stop",
    }
    assert llm["status"] == "ok"


def test_tool_calls_are_recorded_in_the_neutral_shape(transport: FakeTransport) -> None:
    client = pulse.wrap(OpenAI(answer))

    client.chat.completions.create(model="gpt-4.1", messages=QUESTION, tools=[{"type": "function"}])

    (span,) = sent(transport)
    assert span["output"] == {
        "role": "assistant",
        "content": None,
        "tool_calls": [{"id": "call_order01", "name": "get_order", "arguments": '{"order_id":"A-1"}'}],
    }
    assert span["attributes"]["gen_ai.response.finish_reasons"] == "tool_calls"
    assert span["attributes"]["gen_ai.usage.cache_read.input_tokens"] == 64  # a part of the input tokens


def test_a_streamed_completion_passes_every_chunk_through_and_is_recorded_at_the_end(
    transport: FakeTransport,
) -> None:
    client = pulse.wrap(OpenAI(answer))
    expected = load_events("openai_chat_stream.jsonl")

    stream = client.chat.completions.create(
        model="gpt-4.1-mini", messages=QUESTION, stream=True, stream_options={"include_usage": True}
    )
    with stream:
        text = "".join(getattr(chunk.choices[0].delta, "content", None) or "" for chunk in stream if chunk.choices)

    assert text == "Your order shipped yesterday."
    assert stream.response.status_code == 200  # other attributes reach the real stream
    (span,) = sent(transport)
    assert len(expected) == 5
    assert span["output"] == {"role": "assistant", "content": "Your order shipped yesterday."}
    assert (span["inputTokens"], span["outputTokens"]) == (19, 6)
    assert span["attributes"]["pulse.stream"] is True
    assert span["attributes"]["pulse.time_to_first_token_ms"] >= 0
    assert "pulse.stream.incomplete" not in span["attributes"]


def test_streamed_tool_call_fragments_are_joined(transport: FakeTransport) -> None:
    client = pulse.wrap(OpenAI(answer))

    for _ in client.chat.completions.create(model="gpt-4.1", messages=QUESTION, tools=[{}], stream=True):
        pass

    (span,) = sent(transport)
    assert span["output"]["tool_calls"] == [
        {"id": "call_order01", "name": "get_order", "arguments": '{"order_id":"A-1"}'}
    ]
    assert "inputTokens" not in span  # no usage without stream_options.include_usage


def test_a_stream_closed_early_is_still_recorded_and_marked_incomplete(transport: FakeTransport) -> None:
    raw = Stream(load_events("openai_chat_stream.jsonl"))
    client = pulse.wrap(OpenAI(lambda *_: raw))

    stream = client.chat.completions.create(model="gpt-4.1-mini", messages=QUESTION, stream=True)
    next(stream)
    next(stream)
    stream.close()

    assert raw.closed
    (span,) = sent(transport)
    assert span["attributes"]["pulse.stream.incomplete"] is True
    assert span["output"]["content"] == "Your order"


def test_a_stream_that_fails_marks_the_span_failed_and_reraises(transport: FakeTransport) -> None:
    client = pulse.wrap(OpenAI(lambda *_: Stream(load_events("openai_chat_stream.jsonl"), fail_after=2)))

    with pytest.raises(ConnectionError, match="stream interrupted"):
        for _ in client.chat.completions.create(model="gpt-4.1-mini", messages=QUESTION, stream=True):
            pass

    (span,) = sent(transport)
    assert span["status"] == "error"
    assert span["errorMessage"] == "ConnectionError: stream interrupted"


def test_an_abandoned_stream_is_recorded_when_collected(transport: FakeTransport) -> None:
    client = pulse.wrap(OpenAI(answer))

    stream = client.chat.completions.create(model="gpt-4.1-mini", messages=QUESTION, stream=True)
    next(stream)
    del stream

    (span,) = sent(transport)
    assert span["attributes"]["pulse.stream.incomplete"] is True


def test_provider_errors_propagate_unchanged_and_mark_the_span(transport: FakeTransport) -> None:
    error = RuntimeError("rate limited")

    def fail(*_: Any) -> Any:
        raise error

    client = pulse.wrap(OpenAI(fail))

    with pytest.raises(RuntimeError) as raised:
        client.chat.completions.create(model="gpt-4.1-mini", messages=QUESTION)

    assert raised.value is error
    (span,) = sent(transport)
    assert span["status"] == "error"
    assert span["errorMessage"] == "RuntimeError: rate limited"
    assert span["name"] == "chat gpt-4.1-mini"


def test_async_clients_are_recorded(transport: FakeTransport) -> None:
    client = pulse.wrap(AsyncOpenAI(async_answer))

    async def main() -> tuple[str, str]:
        response = await client.chat.completions.create(model="gpt-4.1-mini", messages=QUESTION)
        stream = await client.chat.completions.create(model="gpt-4.1-mini", messages=QUESTION, stream=True)
        async with stream:
            text = "".join(
                [getattr(chunk.choices[0].delta, "content", None) or "" async for chunk in stream if chunk.choices]
            )
        return response.choices[0].message.content, text

    assert run(main()) == ("Your order shipped yesterday.", "Your order shipped yesterday.")
    first, second = sent(transport)
    assert first["outputTokens"] == 6
    assert second["attributes"]["pulse.stream"] is True
    assert second["output"]["content"] == "Your order shipped yesterday."


def test_async_errors_are_recorded(transport: FakeTransport) -> None:
    def fail(*_: Any) -> Any:
        raise TimeoutError("provider timed out")

    client = pulse.wrap(AsyncOpenAI(fail))

    with pytest.raises(TimeoutError):
        run(client.chat.completions.create(model="gpt-4.1-mini", messages=QUESTION))

    (span,) = sent(transport)
    assert span["status"] == "error"


def test_the_responses_api_is_recorded(transport: FakeTransport) -> None:
    client = pulse.wrap(OpenAI(answer))

    client.responses.create(model="gpt-5-mini", instructions="Be brief.", input="Capital of France?")
    for _ in client.responses.create(model="gpt-5-mini", input="Capital of France?", stream=True):
        pass

    plain, streamed = sent(transport)
    assert plain["name"] == "chat gpt-5-mini"
    assert plain["input"] == {"instructions": "Be brief.", "input": "Capital of France?"}
    assert plain["output"] == {
        "role": "assistant",
        "content": "Paris.",
        "tool_calls": [{"id": "call_weather1", "name": "get_weather", "arguments": '{"city":"Paris"}'}],
    }
    assert (plain["inputTokens"], plain["outputTokens"]) == (36, 70)
    assert plain["attributes"]["pulse.usage.reasoning_tokens"] == 64
    assert plain["attributes"]["gen_ai.response.finish_reasons"] == "completed"
    assert streamed["output"] == {"role": "assistant", "content": "Paris."}
    assert streamed["outputTokens"] == 3


def test_openai_cache_reads_and_writes_are_recorded_with_their_lifetime(transport: FakeTransport) -> None:
    def cached(endpoint: str, kwargs: dict[str, Any]) -> Any:
        response = load("openai_response.json")
        response.usage.input_tokens = 15_000
        response.usage.input_tokens_details = SimpleNamespace(
            cached_tokens=12_000,
            cache_write_tokens=3_000,
            cache_write_tokens_details=SimpleNamespace(ttl_30m_tokens=1_000, ttl_12h_tokens=2_000),
        )
        return response

    pulse.wrap(OpenAI(cached)).responses.create(model="gpt-5-mini", input="Capital of France?")

    (span,) = sent(transport)
    assert span["inputTokens"] == 15_000  # OpenAI's input count already holds the cached tokens
    attributes = span["attributes"]
    assert attributes["gen_ai.usage.cache_read.input_tokens"] == 12_000
    assert attributes["gen_ai.usage.cache_creation.input_tokens"] == 3_000
    assert attributes["pulse.usage.cache_creation.long_input_tokens"] == 2_000


def test_a_responses_stream_without_a_final_event_keeps_the_text(transport: FakeTransport) -> None:
    events = load_events("openai_response_stream.jsonl")[:3]
    client = pulse.wrap(OpenAI(lambda *_: Stream(events)))

    for _ in client.responses.create(model="gpt-5-mini", input="Capital of France?", stream=True):
        pass

    (span,) = sent(transport)
    assert span["output"] == {"role": "assistant", "content": "Paris."}


def test_embeddings_are_recorded_without_the_vectors(transport: FakeTransport) -> None:
    client = pulse.wrap(OpenAI(answer))

    client.embeddings.create(model="text-embedding-3-small", input=["order A-1", "refund"])

    (span,) = sent(transport)
    assert span["name"] == "embeddings text-embedding-3-small"
    assert span["inputTokens"] == 8
    assert "outputTokens" not in span
    assert "output" not in span
    assert span["input"] == ["order A-1", "refund"]
    assert span["attributes"] == {"pulse.embeddings.count": 2, "pulse.embeddings.dimensions": 4}


def test_without_content_capture_only_metadata_is_sent() -> None:
    fake = FakeTransport()
    pulse.init(api_key="pk_test", transport=fake, capture_content=False, flush_interval=0.05)
    try:
        pulse.wrap(OpenAI(answer)).chat.completions.create(model="gpt-4.1-mini", messages=QUESTION)
        (span,) = sent(fake)
    finally:
        pulse.init(enabled=False)

    assert "input" not in span
    assert "output" not in span
    assert span["outputTokens"] == 6
