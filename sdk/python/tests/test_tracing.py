from __future__ import annotations

import asyncio
import re

import pytest

import pulse
from pulse._tracer import Tracer, follow

from .conftest import FakeTransport, sent

TIMESTAMP = re.compile(r"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{3}Z$")


def test_nested_spans_share_the_trace_and_link_to_their_parent(transport: FakeTransport) -> None:
    with (
        pulse.trace("answer_ticket") as root,
        pulse.span("search", kind="retrieval") as child,
        pulse.span("rerank", kind="tool") as grandchild,
    ):
        pass

    spans = {span["name"]: span for span in sent(transport)}
    assert {span["traceId"] for span in spans.values()} == {root.trace_id}
    assert "parentSpanId" not in spans["answer_ticket"]
    assert spans["search"]["parentSpanId"] == root.span_id
    assert spans["rerank"]["parentSpanId"] == child.span_id
    assert grandchild.parent_span_id == child.span_id
    assert pulse.current_span() is None


def test_context_survives_await_and_concurrent_tasks(transport: FakeTransport) -> None:
    @pulse.span(kind="tool")
    async def lookup(item: int) -> int:
        await asyncio.sleep(0.01)
        return item * 2

    @pulse.trace(name="pipeline")
    async def pipeline() -> list[int]:
        return list(await asyncio.gather(*(lookup(i) for i in range(3))))

    assert asyncio.run(pipeline()) == [0, 2, 4]

    spans = sent(transport)
    root = next(span for span in spans if span["name"] == "pipeline")
    children = [span for span in spans if span["name"].endswith("lookup")]
    assert len(children) == 3
    assert all(child["parentSpanId"] == root["spanId"] for child in children)
    assert len({child["spanId"] for child in children}) == 3


def test_decorators_default_the_name_to_the_function(transport: FakeTransport) -> None:
    @pulse.trace(user_ref="user-42")
    def answer_ticket() -> str:
        return "done"

    assert answer_ticket() == "done"
    (span,) = sent(transport)
    assert span["name"].endswith("answer_ticket")
    assert span["trace"] == {"name": span["name"], "userRef": "user-42"}


def test_errors_are_recorded_and_still_raised(transport: FakeTransport) -> None:
    with pytest.raises(ValueError, match="boom"), pulse.trace("failing"):
        raise ValueError("boom")

    (span,) = sent(transport)
    assert span["status"] == "error"
    assert span["errorMessage"] == "ValueError: boom"


def test_trace_fields_belong_to_the_root_span_only(transport: FakeTransport) -> None:
    with pulse.trace("outer", tags=["beta"]), pulse.trace("inner", user_ref="ignored"):
        pass

    spans = {span["name"]: span for span in sent(transport)}
    assert spans["outer"]["trace"]["tags"] == ["beta"]
    assert "trace" not in spans["inner"]


def test_sampling_is_decided_once_per_trace() -> None:
    fake = FakeTransport()
    pulse.init(api_key="pk_test", transport=fake, sample_rate=0.0, flush_interval=0.05)
    try:
        with pulse.trace("unsampled") as root, pulse.span("child") as child:
            assert not root.sampled
            assert not child.sampled
        assert sent(fake) == []
    finally:
        pulse.init(enabled=False)


def test_content_capture_can_be_switched_off() -> None:
    fake = FakeTransport()
    pulse.init(api_key="pk_test", transport=fake, capture_content=False, flush_interval=0.05)
    try:
        with pulse.span("chat", kind="llm") as span:
            span.set_input({"prompt": "my email is a@b.c"})
            span.set_output("hello")
            span.set_usage(10, 5)
        (wire,) = sent(fake)
        assert "input" not in wire
        assert "output" not in wire
        assert wire["inputTokens"] == 10
    finally:
        pulse.init(enabled=False)


def test_spans_match_the_ingest_contract(transport: FakeTransport) -> None:
    with pulse.span("chat.completions", kind="llm") as span:
        span.set_model("OpenAI", "gpt-4.1")
        span.set_usage(812, 164)
        span.set_input({"messages": [{"role": "user", "content": "hi"}]})
        span.set_attribute("temperature", 0.2)

    (wire,) = sent(transport)
    assert re.fullmatch(r"[0-9a-f]{32}", wire["traceId"])
    assert re.fullmatch(r"[0-9a-f]{16}", wire["spanId"])
    assert TIMESTAMP.match(wire["startedAt"])
    assert TIMESTAMP.match(wire["endedAt"])
    assert wire["endedAt"] >= wire["startedAt"]
    assert wire["kind"] == "llm"
    assert wire["provider"] == "openai"
    assert wire["attributes"] == {"temperature": 0.2}
    url, _, headers = transport.requests[0]
    assert url == "https://pulse.test/v1/spans"
    assert headers["Authorization"] == "Bearer pk_test"
    assert headers["Content-Encoding"] == "gzip"


def test_without_a_key_spans_are_no_ops() -> None:
    pulse.init(enabled=False)
    with pulse.trace("local") as span:
        span.set_attribute("works", True)
    assert pulse.flush(timeout=1)


def test_a_pasted_key_is_sent_without_what_the_terminal_added() -> None:
    fake = FakeTransport()
    pulse.init(api_key="\x1b[200~pk_test\x1b[201~\r\n", transport=fake, flush_interval=0.05)
    try:
        with pulse.trace("pasted"):
            pass
        assert len(sent(fake)) == 1
        _, _, headers = fake.requests[0]
        assert headers["Authorization"] == "Bearer pk_test"
    finally:
        pulse.init(enabled=False)


def test_a_key_with_invisible_characters_sends_nothing_and_says_why(caplog: pytest.LogCaptureFixture) -> None:
    fake = FakeTransport()
    key = "pk_secret\x1bvalue"
    with caplog.at_level("WARNING", logger="pulse"):
        client = pulse.init(api_key=key, transport=fake, flush_interval=0.05)
    try:
        with pulse.trace("unsent"):
            pass
        assert pulse.flush(timeout=1)
        assert client.exporter is None
        assert fake.requests == []
        assert "invisible characters" in caplog.text
        assert "secret" not in caplog.text
    finally:
        pulse.init(enabled=False)


def test_unknown_kinds_are_rejected_early() -> None:
    with pytest.raises(ValueError, match="kind"):
        pulse.span("x", kind="robot")  # type: ignore[arg-type]


def test_sdk_failures_never_reach_the_application(transport: FakeTransport, monkeypatch: pytest.MonkeyPatch) -> None:
    def broken(*args: object, **kwargs: object) -> None:
        raise RuntimeError("SDK bug")

    monkeypatch.setattr(Tracer, "start", broken)
    with pulse.span("still runs") as span:
        result = 21 * 2
    assert result == 42
    assert not span.sampled

    monkeypatch.undo()
    monkeypatch.setattr(Tracer, "finish", broken)
    with pulse.span("still finishes"):
        pass


def test_a_framework_says_which_of_its_steps_is_running(
    transport: FakeTransport, monkeypatch: pytest.MonkeyPatch
) -> None:
    monkeypatch.setattr("pulse._tracer._framework_spans", [])
    tracer = pulse._client.tracer
    with pulse.trace("app") as outer:
        step = tracer.start("step", "chain", None)
        follow(lambda: step)
        with pulse.span("inside the step") as inner:
            # The step started before this span, so what comes next belongs to the span.
            deepest = tracer.start("deepest", "tool", None, parent=step)
        tracer.finish(deepest)
        tracer.finish(step)

    assert step.parent_span_id == outer.span_id
    assert inner.parent_span_id == step.span_id
    assert deepest.parent_span_id == inner.span_id
