from __future__ import annotations

import enum
import json
from dataclasses import dataclass
from datetime import UTC, datetime, timedelta
from types import SimpleNamespace
from typing import Any

import pulse
from pulse import _wire
from pulse._exporter import BatchExporter
from pulse._span import Span, TraceInfo
from pulse._tracer import Tracer

from .conftest import FakeTransport, sent
from .test_exporter import make


def new_span(**fields: Any) -> Span:
    defaults: dict[str, Any] = {
        "trace_id": "a" * 32,
        "span_id": "b" * 16,
        "parent_span_id": None,
        "kind": "llm",
        "name": "call",
        "started_at": datetime.now(UTC),
        "sampled": True,
        "capture_content": True,
    }
    return Span(**(defaults | fields))


# -- captured content ----------------------------------------------------------------------------


def test_captured_input_is_a_snapshot_of_the_call(transport: FakeTransport) -> None:
    history = [{"role": "user", "content": "first question"}]
    with pulse.span("chat", kind="llm") as span:
        span.set_input({"messages": history})
        history.append({"role": "assistant", "content": "added after the call"})

    (wire,) = sent(transport)
    assert wire["input"] == {"messages": [{"role": "user", "content": "first question"}]}


def test_content_larger_than_32_kib_becomes_the_api_truncation_marker() -> None:
    span = new_span()
    span.set_output("x" * 40_000)

    assert span.output["pulseTruncated"] is True
    assert span.output["originalBytes"] == 40_002  # the JSON string, quotes included
    assert len(span.output["preview"]) == 1024


def test_content_just_under_the_limit_is_kept() -> None:
    span = new_span()
    span.set_output("x" * (_wire.MAX_CONTENT_BYTES - 2))
    assert span.output == "x" * (_wire.MAX_CONTENT_BYTES - 2)


class Colour(enum.Enum):
    RED = "red"


@dataclass
class Point:
    x: int
    y: int


class PydanticLike:
    def __init__(self, **fields: Any) -> None:
        self.fields = fields

    def model_dump(self, *, exclude_none: bool) -> dict[str, Any]:
        assert exclude_none
        return dict(self.fields)


class BrokenModel:
    def __init__(self) -> None:
        self.visible = 1
        self._hidden = 2

    def model_dump(self, *, exclude_none: bool) -> dict[str, Any]:
        raise RuntimeError("cannot dump")


def test_to_json_copies_common_python_and_sdk_types() -> None:
    generator = (n for n in range(3))
    value = {
        1: Colour.RED,
        "point": Point(1, 2),
        "model": PydanticLike(role="user", content="hi", sent=datetime(2026, 1, 2, tzinfo=UTC)),
        "namespace": SimpleNamespace(text="ok", _private="no"),
        "broken": BrokenModel(),
        "bytes": b"\x00\x01",
        "tuple": (1, 2.5, None, True),
        "set": {"only"},
        "nan": float("nan"),
        "generator": generator,
    }

    copy = _wire.to_json(value)

    assert copy["1"] == "red"
    assert copy["point"] == {"x": 1, "y": 2}
    assert copy["model"] == {"role": "user", "content": "hi", "sent": "2026-01-02T00:00:00+00:00"}
    assert copy["namespace"] == {"text": "ok"}
    assert copy["broken"] == {"visible": 1}
    assert copy["bytes"] == "<2 bytes>"
    assert copy["tuple"] == [1, 2.5, None, True]
    assert copy["set"] == ["only"]
    assert copy["nan"] == "nan"
    assert copy["generator"].startswith("<generator")
    assert next(generator) == 0  # never consumed
    json.dumps(copy)


def test_deep_nesting_is_cut_to_stay_within_the_api_depth_limit() -> None:
    value: Any = "leaf"
    for _ in range(50):
        value = [value]

    copy = _wire.to_json(value)

    depth = 0
    while isinstance(copy, list):
        copy, depth = copy[0], depth + 1
    assert depth == 20
    assert copy == "…"


def test_content_that_cannot_be_serialised_is_dropped_not_raised() -> None:
    class Hostile:
        @property
        def __dict__(self) -> dict[str, Any]:  # type: ignore[override]
            raise RuntimeError("no")

        def __str__(self) -> str:
            raise RuntimeError("no")

    assert _wire.content(Hostile()) is None


# -- wire fields ---------------------------------------------------------------------------------


def test_invalid_names_identifiers_and_counts_are_cleaned() -> None:
    span = new_span(name="line one\nline two\x07" + "y" * 300)
    span.set_model("Open AI", "gpt 4o\tmini")
    span.set_usage(-1, 20_000_000)

    wire = span.to_wire()

    assert wire["name"].startswith("line one line two ")
    assert len(wire["name"]) == 256
    assert wire["provider"] == "open-ai"
    assert wire["model"] == "gpt-4o-mini"
    assert "inputTokens" not in wire
    assert wire["outputTokens"] == 10_000_000


def test_an_empty_name_falls_back_and_empty_identifiers_are_omitted() -> None:
    span = new_span(name="\n\t")
    span.provider, span.model = "   ", None

    wire = span.to_wire()

    assert wire["name"] == "span"
    assert "provider" not in wire
    assert "model" not in wire


def test_attributes_are_bounded_to_64_scalar_properties_within_16_kib() -> None:
    span = new_span()
    for i in range(70):
        span.set_attribute(f"key{i}", i)
    span.attributes["object"] = {"nested": True}
    span.attributes["inf"] = float("inf")

    attributes = span.to_wire()["attributes"]

    assert len(attributes) == 64
    assert "key63" in attributes
    assert "key64" not in attributes

    big = new_span()
    for i in range(30):
        big.set_attribute(f"text{i}", "z" * 2000)
    big.attributes["object"] = {"nested": True}
    big.attributes["inf"] = float("inf")
    bounded = big.to_wire()["attributes"]

    assert len(json.dumps(bounded).encode()) <= 16 * 1024
    assert all(len(value) <= 1024 for value in bounded.values() if isinstance(value, str))
    assert bounded["object"] == "{'nested': True}"
    assert bounded["inf"] == "inf"


def test_trace_fields_are_bounded() -> None:
    info = TraceInfo(
        name="n" * 300,
        user_ref="",
        session_ref="s" * 300,
        tags=["a", "a", "", "t" * 80, *[f"tag{i}" for i in range(30)]],
        metadata={f"m{i}": "v" * 200 for i in range(80)},
    )
    wire = new_span(trace=info).to_wire()["trace"]

    assert len(wire["name"]) == 256
    assert "userRef" not in wire
    assert len(wire["sessionRef"]) == 256
    assert wire["tags"][:2] == ["a", "t" * 64]
    assert len(wire["tags"]) == 20
    assert len(json.dumps(wire["metadata"]).encode()) <= 8 * 1024
    assert len(wire["metadata"]) <= 64


def test_spans_longer_than_a_day_are_clamped() -> None:
    started = datetime.now(UTC) - timedelta(days=2)
    span = new_span(started_at=started, ended_at=started + timedelta(days=2))

    wire = span.to_wire()

    assert wire["endedAt"] == _iso(started + timedelta(hours=24))


def test_spans_older_than_the_api_accepts_are_not_sent() -> None:
    received: list[dict[str, Any]] = []

    class Sink:
        def enqueue(self, span: dict[str, Any]) -> None:
            received.append(span)

    tracer = Tracer(Sink(), sample_rate=1.0, capture_content=False)
    tracer.finish(new_span(started_at=datetime.now(UTC) - timedelta(days=8)))
    tracer.finish(new_span())

    assert len(received) == 1


# -- request bodies ------------------------------------------------------------------------------


def test_batches_larger_than_one_mebibyte_are_split() -> None:
    fake = FakeTransport()
    exporter: BatchExporter = make(fake)
    for i in range(100):
        exporter.enqueue({"spanId": f"{i:016x}", "input": "p" * 30_000})

    assert exporter.flush(timeout=10)
    exporter.shutdown()

    assert len(fake.spans) == 100
    assert len(fake.requests) >= 4
    assert all(
        len(json.dumps(body, separators=(",", ":")).encode()) <= _wire.MAX_BODY_BYTES for _, body, _ in fake.requests
    )


def _iso(value: datetime) -> str:
    return value.isoformat(timespec="milliseconds").replace("+00:00", "Z")
