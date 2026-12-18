from __future__ import annotations

import asyncio
import logging
from typing import Any

import pytest

import pulse
from pulse._prompt import current_prompt

from .conftest import FakeTransport, sent
from .fakes import OpenAI, load

QUESTION = [{"role": "user", "content": "Where is my order A-1?"}]


def attributes(span: dict[str, Any]) -> dict[str, Any]:
    values: dict[str, Any] = span.get("attributes", {})
    return values


def prompt_of(span: dict[str, Any]) -> tuple[Any, Any]:
    return attributes(span).get("gen_ai.prompt.name"), attributes(span).get("gen_ai.prompt.version")


def test_model_calls_in_a_prompt_block_carry_its_name_and_version(transport: FakeTransport) -> None:
    client = pulse.wrap(OpenAI(lambda endpoint, kwargs: load("openai_chat.json")))

    with pulse.trace("support"), pulse.prompt("answer_ticket", version="4"):
        client.chat.completions.create(model="gpt-4.1-mini", messages=QUESTION)

    spans = {span["name"]: span for span in sent(transport)}
    assert prompt_of(spans["chat gpt-4.1-mini"]) == ("answer_ticket", "4")
    assert prompt_of(spans["support"]) == (None, None)


def test_only_model_call_spans_get_the_prompt(transport: FakeTransport) -> None:
    with pulse.prompt("answer_ticket", version="4"):
        with pulse.span("search", kind="retrieval"):
            pass
        with pulse.span("own call", kind="llm"):
            pass

    spans = {span["name"]: span for span in sent(transport)}
    assert prompt_of(spans["search"]) == (None, None)
    assert prompt_of(spans["own call"]) == ("answer_ticket", "4")


def test_the_innermost_block_wins_and_the_outer_one_comes_back(transport: FakeTransport) -> None:
    with pulse.prompt("answer_ticket", version="4"):
        with pulse.prompt("classify_ticket"), pulse.span("classify", kind="llm"):
            pass
        with pulse.span("answer", kind="llm"):
            pass
    with pulse.span("after", kind="llm"):
        pass

    spans = {span["name"]: span for span in sent(transport)}
    assert prompt_of(spans["classify"]) == ("classify_ticket", None)
    assert prompt_of(spans["answer"]) == ("answer_ticket", "4")
    assert prompt_of(spans["after"]) == (None, None)
    assert current_prompt() is None


def test_a_whole_number_version_is_sent_as_its_digits_and_labels_are_trimmed(transport: FakeTransport) -> None:
    with pulse.prompt("  answer_ticket ", version=12), pulse.span("call", kind="llm"):
        pass

    (span,) = sent(transport)
    assert prompt_of(span) == ("answer_ticket", "12")


def test_the_decorator_and_async_blocks_follow_await(transport: FakeTransport) -> None:
    @pulse.prompt("answer_ticket", version="5")
    async def answer(item: int) -> int:
        await asyncio.sleep(0.01)
        with pulse.span(f"call {item}", kind="llm"):
            return item

    async def classify() -> None:
        async with pulse.prompt("classify_ticket", version="1"):
            await asyncio.sleep(0.01)
            with pulse.span("classify", kind="llm"):
                pass

    async def run() -> None:
        await asyncio.gather(answer(1), classify(), answer(2))

    asyncio.run(run())

    spans = {span["name"]: span for span in sent(transport)}
    assert prompt_of(spans["call 1"]) == ("answer_ticket", "5")
    assert prompt_of(spans["call 2"]) == ("answer_ticket", "5")
    assert prompt_of(spans["classify"]) == ("classify_ticket", "1")


def test_the_sync_decorator_marks_calls_on_every_run(transport: FakeTransport) -> None:
    @pulse.prompt("answer_ticket", version="v2")
    def answer() -> None:
        with pulse.span("call", kind="llm"):
            pass

    answer()
    answer()

    assert [prompt_of(span) for span in sent(transport)] == [("answer_ticket", "v2")] * 2


@pytest.mark.parametrize("version", ["", "line\nbreak", "v" * 65, -1, 1.5, True])
def test_an_unusable_version_is_left_out_with_a_warning(
    transport: FakeTransport, caplog: pytest.LogCaptureFixture, version: Any
) -> None:
    with (
        caplog.at_level(logging.WARNING, logger="pulse"),
        pulse.prompt("answer_ticket", version=version),
        pulse.span("call", kind="llm"),
    ):
        pass

    (span,) = sent(transport)
    assert prompt_of(span) == ("answer_ticket", None)
    assert "prompt version" in caplog.text


@pytest.mark.parametrize("name", ["", "   ", "tab\there", "n" * 129, 7, None])
def test_an_unusable_name_records_no_prompt_and_keeps_the_outer_one(
    transport: FakeTransport, caplog: pytest.LogCaptureFixture, name: Any
) -> None:
    with (
        caplog.at_level(logging.WARNING, logger="pulse"),
        pulse.prompt("answer_ticket", version="4"),
        pulse.prompt(name, version="9"),
        pulse.span("call", kind="llm"),
    ):
        pass

    (span,) = sent(transport)
    assert prompt_of(span) == ("answer_ticket", "4")
    assert "prompt name" in caplog.text


def test_a_name_at_its_limit_is_kept(transport: FakeTransport) -> None:
    with pulse.prompt("n" * 128, version="v" * 64), pulse.span("call", kind="llm"):
        pass

    (span,) = sent(transport)
    assert prompt_of(span) == ("n" * 128, "v" * 64)


def test_prompt_blocks_cost_nothing_without_a_key() -> None:
    pulse.init(enabled=False)

    with pulse.prompt("answer_ticket", version="4") as prompt, pulse.span("call", kind="llm") as span:
        pass

    assert prompt is not None
    assert prompt.name == "answer_ticket"
    assert span.attributes == {"gen_ai.prompt.name": "answer_ticket", "gen_ai.prompt.version": "4"}
