from __future__ import annotations

import logging
import threading
from collections.abc import Mapping
from typing import Any

import pytest

import pulse
from pulse._config import Config
from pulse._exporter import BatchExporter

from .conftest import FakeTransport, sent

TRACE = "4bf92f3577b34da6a3ce929d0e0e4736"


def feedback(transport: FakeTransport) -> list[dict[str, Any]]:
    assert pulse.flush(timeout=5)
    return transport.feedback


def test_a_rating_reaches_the_feedback_endpoint_with_the_key(transport: FakeTransport) -> None:
    pulse.feedback(TRACE, "down", comment="  It answered another question.\n")
    pulse.feedback(TRACE.upper(), "up")
    pulse.feedback(TRACE, "none", comment="never mind")

    assert feedback(transport) == [
        {"traceId": TRACE, "rating": "down", "comment": "It answered another question."},
        {"traceId": TRACE, "rating": "up"},
        {"traceId": TRACE, "rating": "none"},
    ]
    url, _, headers = transport.requests[0]
    assert url == "https://pulse.test/v1/feedback"
    assert headers["Authorization"] == "Bearer pk_test"


def test_the_current_trace_id_is_that_of_the_answer(transport: FakeTransport) -> None:
    assert pulse.current_trace_id() is None

    with pulse.trace("answer_ticket"):
        outer = pulse.current_trace_id()
        with pulse.span("search"):
            assert pulse.current_trace_id() == outer

    assert pulse.current_trace_id() is None
    assert [span["traceId"] for span in sent(transport)] == [outer, outer]


def test_a_trace_that_is_not_recorded_has_no_id_and_its_feedback_does_nothing(
    caplog: pytest.LogCaptureFixture,
) -> None:
    fake = FakeTransport()
    pulse.init(api_key="pk_test", transport=fake, sample_rate=0.0)
    with pulse.trace("sampled out"):
        assert pulse.current_trace_id() is None
        pulse.feedback(pulse.current_trace_id(), "up")
    assert pulse.flush(timeout=5)

    pulse.init(enabled=False)
    with pulse.trace("off"):
        assert pulse.current_trace_id() is None
    pulse.feedback(TRACE, "up")

    assert fake.requests == []
    assert caplog.records == []


def test_a_comment_is_masked_before_it_is_cut(transport: FakeTransport) -> None:
    # The address crosses the limit: cutting first would leave most of it unmasked.
    pulse.feedback(TRACE, "down", comment="x" * 1_990 + " anna.kovalenko@example.com")
    pulse.feedback(TRACE, "down", comment="Write to anna@example.com. " + "y" * 100_000)

    crossing, long = (body["comment"] for body in feedback(transport))
    assert len(crossing) == 2_000
    assert "anna" not in crossing
    assert crossing.startswith("x" * 1_990 + " <email:")
    assert len(long) == 2_000
    assert long.startswith("Write to <email:")
    assert long.endswith("y…")


def test_without_content_capture_only_the_rating_is_sent() -> None:
    fake = FakeTransport()
    pulse.init(api_key="pk_test", transport=fake, capture_content=False)
    pulse.feedback(TRACE, "down", comment="Private words.")

    assert feedback(fake) == [{"traceId": TRACE, "rating": "down"}]
    pulse.init(enabled=False)


@pytest.mark.parametrize(
    ("trace_id", "rating", "warning"),
    [
        ("evil\nid", "up", "trace id"),
        ("0" * 32, "up", "trace id"),
        (42, "up", "trace id"),
        (TRACE, "great <script>", "rating"),
        (TRACE, None, "rating"),
        (TRACE, ["up"], "rating"),
    ],
)
def test_a_value_pulse_cannot_use_is_a_warning_that_does_not_repeat_it(
    transport: FakeTransport, caplog: pytest.LogCaptureFixture, trace_id: Any, rating: Any, warning: str
) -> None:
    with caplog.at_level(logging.WARNING, logger="pulse"):
        pulse.feedback(trace_id, rating)

    assert feedback(transport) == []
    (record,) = caplog.records
    assert warning in record.getMessage()
    assert "evil" not in record.getMessage()
    assert "script" not in record.getMessage()


def test_a_comment_that_is_not_text_is_left_out(transport: FakeTransport, caplog: pytest.LogCaptureFixture) -> None:
    pulse.feedback(TRACE, "up", comment={"text": "hi"})  # type: ignore[arg-type]
    pulse.feedback(TRACE, "up", comment="   ")

    assert feedback(transport) == [{"traceId": TRACE, "rating": "up"}] * 2
    assert len(caplog.records) == 1


def test_half_a_character_in_a_comment_is_repaired(transport: FakeTransport) -> None:
    pulse.feedback(TRACE, "up", comment="Дякую 👍 half \ud83d")

    assert feedback(transport) == [{"traceId": TRACE, "rating": "up", "comment": "Дякую 👍 half ?"}]


def exporter(transport: Any, **settings: Any) -> BatchExporter:
    config = Config(api_key="pk_test", endpoint="https://pulse.test", flush_interval=0.05, **settings)
    return BatchExporter(config, transport, random_fraction=lambda: 0.0)


def test_feedback_is_retried_like_spans_and_then_dropped() -> None:
    fake = FakeTransport([(503, {"Retry-After": "0"}), (204, {}), *[(503, {"Retry-After": "0"})] * 2, (400, {})])
    sender = exporter(fake, max_retries=1)
    for rating in ("up", "down", "none"):
        sender.enqueue_feedback({"traceId": TRACE, "rating": rating})

    assert sender.flush(timeout=5)
    assert [body["rating"] for body in fake.feedback] == ["up", "up", "down", "down", "none"]
    assert sender.dropped_feedback == 2  # one gave up, one was rejected
    assert sender.dropped == 0
    sender.shutdown()


def test_spans_and_feedback_take_turns_and_the_feedback_queue_is_bounded() -> None:
    release = threading.Event()
    urls: list[str] = []

    def blocking(url: str, body: bytes, headers: Mapping[str, str], timeout: float) -> tuple[int, Mapping[str, str]]:
        urls.append(url.rsplit("/", 1)[1])
        release.wait(5)
        return 202, {}

    sender = exporter(blocking, max_batch_spans=1)
    for number in range(3):
        sender.enqueue({"spanId": f"{number:016x}"})
        sender.enqueue_feedback({"traceId": TRACE, "rating": "up"})
    for _ in range(1_005):
        sender.enqueue_feedback({"traceId": TRACE, "rating": "down"})

    assert sender.dropped_feedback in (7, 8)  # the sender may already hold one
    release.set()
    assert sender.flush(timeout=20)
    assert urls.count("spans") == 3
    assert "feedback" in urls[: urls.index("spans", 2) + 1]  # spans still queued did not hold it back
    sender.shutdown()
