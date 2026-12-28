"""A span: one step of a trace, in the shape of the ingest contract (docs/api/ingest.md)."""

from __future__ import annotations

import itertools
from dataclasses import dataclass, field
from datetime import UTC, datetime, timedelta
from typing import TYPE_CHECKING, Any, Literal

from pulse import _wire

if TYPE_CHECKING:
    from pulse._privacy import Masker

SpanKind = Literal["llm", "tool", "retrieval", "chain", "agent"]
KINDS: frozenset[str] = frozenset({"llm", "tool", "retrieval", "chain", "agent"})

_MAX_ERROR_MESSAGE = 4096
_MAX_DURATION = timedelta(hours=24)
_order = itertools.count()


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
    privacy: Masker | None = field(default=None, repr=False)
    order: int = field(default_factory=_order.__next__, repr=False)
    """Spans in the order they started, which a clock cannot always tell. Not sent."""

    def set_attribute(self, key: str, value: str | int | float | bool | None) -> None:
        """Attaches a small value; text is masked by Privacy Shield like captured content."""
        if isinstance(value, str) and self.privacy is not None:
            value = self.privacy.mask(value, self.attributes)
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
        """
        Records the prompt or arguments, unless content capture is off. A copy is taken
        now, so later changes to ``value`` are not recorded; above 32 KiB only a preview is kept.
        """
        if self.capture_content:
            self.input = _wire.content(value, self.privacy, self.attributes)

    def set_output(self, value: Any) -> None:
        """Records the completion or result, unless content capture is off (copied like ``set_input``)."""
        if self.capture_content:
            self.output = _wire.content(value, self.privacy, self.attributes)

    def record_error(self, error: BaseException | str) -> None:
        """Marks the span as failed. The message is masked: errors often quote the input."""
        self.status = "error"
        message = error if isinstance(error, str) else f"{type(error).__name__}: {error}"
        if self.privacy is not None:
            message = self.privacy.mask(message, self.attributes)
        self.error_message = message[:_MAX_ERROR_MESSAGE]

    def mask_trace(self) -> None:
        """Masks the trace-level fields a root span carries (user and session references, tags, metadata)."""
        info, masker = self.trace, self.privacy
        if info is None or masker is None:
            return
        counts = self.attributes
        self.trace = TraceInfo(
            name=info.name,
            user_ref=masker.mask(info.user_ref, counts) if info.user_ref else info.user_ref,
            session_ref=masker.mask(info.session_ref, counts) if info.session_ref else info.session_ref,
            tags=[masker.mask(str(tag), counts) for tag in info.tags],
            metadata=masker.mask_tree(_wire.to_json(info.metadata), counts),
        )

    def end(self) -> None:
        """Stamps the end time (idempotent)."""
        if self.ended_at is None:
            self.ended_at = datetime.now(UTC)

    def to_wire(self) -> dict[str, Any]:
        """
        The span as the ingest API expects it (camelCase, RFC 3339 UTC timestamps). Values
        the API would reject are cleaned or dropped here, because one invalid span makes
        the API reject its whole batch.
        """
        ended = min(max(self.ended_at or datetime.now(UTC), self.started_at), self.started_at + _MAX_DURATION)
        wire: dict[str, Any] = {
            "traceId": self.trace_id,
            "spanId": self.span_id,
            "kind": self.kind,
            "name": _wire.text(self.name, 256) or "span",
            "startedAt": _timestamp(self.started_at),
            "endedAt": _timestamp(ended),
            "status": self.status,
        }
        optional: dict[str, Any] = {
            "parentSpanId": self.parent_span_id,
            "errorMessage": self.error_message,
            "provider": _wire.token(self.provider, 64),
            "model": _wire.token(self.model, 128),
            "inputTokens": _wire.token_count(self.input_tokens),
            "outputTokens": _wire.token_count(self.output_tokens),
            "input": self.input,
            "output": self.output,
            "attributes": _wire.attributes(self.attributes),
        }
        wire.update({key: value for key, value in optional.items() if value is not None})
        if self.trace is not None:
            trace = {
                "name": _wire.text(self.trace.name, 256),
                "userRef": _wire.text(self.trace.user_ref, 256),
                "sessionRef": _wire.text(self.trace.session_ref, 256),
                "tags": _wire.tags(self.trace.tags),
                "metadata": _wire.metadata(self.trace.metadata),
            }
            wire["trace"] = {key: value for key, value in trace.items() if value is not None}
        return wire


def _timestamp(value: datetime) -> str:
    return value.astimezone(UTC).isoformat(timespec="milliseconds").replace("+00:00", "Z")
