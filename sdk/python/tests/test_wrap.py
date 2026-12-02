from __future__ import annotations

import logging
from types import SimpleNamespace
from typing import Any

import pytest

import pulse

from .conftest import FakeTransport, sent
from .fakes import Groq, OpenAI, load

QUESTION = [{"role": "user", "content": "hi"}]


def reply(*_: Any) -> Any:
    return load("openai_chat.json")


def test_the_wrapped_client_behaves_like_the_original() -> None:
    raw = OpenAI(reply)
    client: Any = pulse.wrap(raw)

    assert client.timeout == 60.0
    assert client.models.list() == ["gpt-4.1-mini"]
    client.timeout = 5.0
    assert raw.timeout == 5.0
    client.custom = "set through the proxy"
    assert raw.custom == "set through the proxy"  # type: ignore[attr-defined]
    del client.custom
    assert not hasattr(raw, "custom")
    assert "chat" in dir(client)
    assert repr(client).startswith("pulse.wrap(")
    with pytest.raises(AttributeError):
        _ = client.does_not_exist


def test_wrapping_twice_returns_the_same_proxy() -> None:
    client = pulse.wrap(OpenAI(reply))
    assert pulse.wrap(client) is client


def test_unknown_clients_are_returned_unchanged(caplog: pytest.LogCaptureFixture) -> None:
    other = SimpleNamespace(complete=lambda: "ok")

    with caplog.at_level(logging.WARNING, logger="pulse"):
        assert pulse.wrap(other) is other

    assert "does not recognise" in caplog.text


def test_a_client_whose_attributes_raise_is_not_recognised() -> None:
    class Hostile:
        def __getattr__(self, name: str) -> Any:
            raise RuntimeError("boom")

    hostile = Hostile()
    assert pulse.wrap(hostile) is hostile


def test_copies_made_with_with_options_stay_instrumented(transport: FakeTransport) -> None:
    client = pulse.wrap(OpenAI(reply))

    faster = client.with_options(timeout=5.0)
    faster.chat.completions.create(model="gpt-4.1-mini", messages=QUESTION)

    assert faster.timeout == 5.0
    assert repr(faster).startswith("pulse.wrap(")
    assert len(sent(transport)) == 1


def test_the_context_manager_yields_the_instrumented_client(transport: FakeTransport) -> None:
    raw = OpenAI(reply)
    with pulse.wrap(raw) as client:
        client.chat.completions.create(model="gpt-4.1-mini", messages=QUESTION)

    assert raw.closed
    assert len(sent(transport)) == 1


def test_compatible_clients_use_their_own_provider_name_or_an_override(transport: FakeTransport) -> None:
    pulse.wrap(Groq(reply)).chat.completions.create(model="llama-4", messages=QUESTION)
    pulse.wrap(OpenAI(reply), provider="Azure").chat.completions.create(model="gpt-4.1-mini", messages=QUESTION)

    groq, azure = sent(transport)
    assert groq["provider"] == "groq"
    assert azure["provider"] == "azure"


def test_wrap_before_init_records_once_pulse_is_configured() -> None:
    pulse.init(enabled=False)
    client = pulse.wrap(OpenAI(reply))
    fake = FakeTransport()
    pulse.init(api_key="pk_test", transport=fake, flush_interval=0.05)
    try:
        client.chat.completions.create(model="gpt-4.1-mini", messages=QUESTION)
        assert len(sent(fake)) == 1
    finally:
        pulse.init(enabled=False)


def test_nothing_is_captured_while_pulse_is_not_configured() -> None:
    pulse.init(enabled=False)
    raw_response = load("openai_chat.json")
    client = pulse.wrap(OpenAI(lambda *_: raw_response))

    assert client.chat.completions.create(model="gpt-4.1-mini", messages=QUESTION) is raw_response


def test_unsampled_calls_skip_all_recording_work() -> None:
    fake = FakeTransport()
    pulse.init(api_key="pk_test", transport=fake, sample_rate=0.0, flush_interval=0.05)
    try:
        pulse.wrap(OpenAI(reply)).chat.completions.create(model="gpt-4.1-mini", messages=QUESTION)
        assert sent(fake) == []
    finally:
        pulse.init(enabled=False)


def test_a_response_pulse_cannot_read_never_breaks_the_call(transport: FakeTransport) -> None:
    class Weird:
        @property
        def choices(self) -> Any:
            raise RuntimeError("unexpected SDK change")

    weird = Weird()
    client = pulse.wrap(OpenAI(lambda *_: weird))

    assert client.chat.completions.create(model="gpt-4.1-mini", messages=QUESTION) is weird
    (span,) = sent(transport)
    assert span["status"] == "ok"
    assert span["model"] == "gpt-4.1-mini"


def test_a_failing_tracer_never_breaks_the_call(monkeypatch: pytest.MonkeyPatch, transport: FakeTransport) -> None:
    def broken(*_: Any, **__: Any) -> Any:
        raise RuntimeError("tracer bug")

    monkeypatch.setattr(pulse._client.tracer, "start", broken)

    response = pulse.wrap(OpenAI(reply)).chat.completions.create(model="gpt-4.1-mini", messages=QUESTION)

    assert response.choices[0].message.content == "Your order shipped yesterday."


def test_stream_flag_without_a_stream_result_is_recorded_as_a_plain_response(transport: FakeTransport) -> None:
    client = pulse.wrap(OpenAI(reply))

    client.chat.completions.create(model="gpt-4.1-mini", messages=QUESTION, stream=True)

    (span,) = sent(transport)
    assert span["outputTokens"] == 6
    assert "pulse.stream" not in span["attributes"]
