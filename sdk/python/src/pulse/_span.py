"""A span: one step of a trace, in the shape of the ingest contract (docs/api/ingest.md)."""

from __future__ import annotations

from dataclasses import dataclass, field
from datetime import UTC, datetime
from typing import Any, Literal

SpanKind = Literal["llm", "tool", "retrieval", "chain", "agent"]
KINDS: frozenset[str] = frozenset({"llm", "tool", "retrieval", "chain", "agent"})

_MAX_ERROR_MESSAGE = 4096


@dataclass(slots=True)
class TraceInfo:
    """Fields that describe the whole trace; sent with its root span."""

    name: str | None = None
    user_ref: str | None = None
    session_ref: str | None = None
    tags: list[str] = field(default_factory=list)
    metadata: dict[str, Any] = field(default_factory=dict)


@dataclass(slots=True)
class Span:
    """A unit of work. Obtain one from ``pulse.span(...)`` or ``pulse.trace(...)``; do not construct directly."""

    trace_id: str
    span_id: str
    parent_span_id: str | None
    kind: str
    name: str
    started_at: datetime
    sampled: bool
    capture_content: bool
    ended_at: datetime | None = None
    status: Literal["ok", "error"] = "ok"
    error_message: str | None = None
    provider: str | None = None
    model: str | None = None
    input_tokens: int | None = None
    output_tokens: int | None = None
    input: Any = None
    output: Any = None
    attributes: dict[str, Any] = field(default_factory=dict)
    trace: TraceInfo | None = None

    def set_attribute(self, key: str, value: str | int | float | bool | None) -> None:
        """Attaches a small, non-sensitive value (it is sent as is)."""
        self.attributes[key] = value

    def set_model(self, provider: str, model: str) -> None:
        """Marks the span as a call to ``model`` at ``provider``; used for pricing."""
        self.provider = provider.lower()
        self.model = model

    def set_usage(self, input_tokens: int | None, output_tokens: int | None) -> None:
        """Records token counts reported by the provider."""
        self.input_tokens = input_tokens
        self.output_tokens = output_tokens

    def set_input(self, value: Any) -> None:
        """Records the prompt or arguments, unless content capture is off."""
        if self.capture_content:
            self.input = value

    def set_output(self, value: Any) -> None:
        """Records the completion or result, unless content capture is off."""
        if self.capture_content:
            self.output = value

    def record_error(self, error: BaseException | str) -> None:
        """Marks the span as failed."""
        self.status = "error"
        message = error if isinstance(error, str) else f"{type(error).__name__}: {error}"
        self.error_message = message[:_MAX_ERROR_MESSAGE]

    def end(self) -> None:
        """Stamps the end time (idempotent)."""
        if self.ended_at is None:
            self.ended_at = datetime.now(UTC)

    def to_wire(self) -> dict[str, Any]:
        """The span as the ingest API expects it (camelCase, RFC 3339 UTC timestamps)."""
        ended = self.ended_at or datetime.now(UTC)
        wire: dict[str, Any] = {
            "traceId": self.trace_id,
            "spanId": self.span_id,
            "kind": self.kind,
            "name": self.name[:256],
            "startedAt": _timestamp(self.started_at),
            "endedAt": _timestamp(max(ended, self.started_at)),
            "status": self.status,
        }
        optional: dict[str, Any] = {
            "parentSpanId": self.parent_span_id,
            "errorMessage": self.error_message,
            "provider": self.provider,
            "model": self.model,
            "inputTokens": self.input_tokens,
            "outputTokens": self.output_tokens,
            "input": self.input,
            "output": self.output,
            "attributes": self.attributes or None,
        }
        wire.update({key: value for key, value in optional.items() if value is not None})
        if self.trace is not None:
            trace = {
                "name": self.trace.name,
                "userRef": self.trace.user_ref,
                "sessionRef": self.trace.session_ref,
                "tags": self.trace.tags or None,
                "metadata": self.trace.metadata or None,
            }
            wire["trace"] = {key: value for key, value in trace.items() if value is not None}
        return wire


def _timestamp(value: datetime) -> str:
    return value.astimezone(UTC).isoformat(timespec="milliseconds").replace("+00:00", "Z")
