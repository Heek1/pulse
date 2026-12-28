"""Creating spans, keeping the current one in context, and handing finished spans to the exporter."""

from __future__ import annotations

import dataclasses
import functools
import inspect
import logging
import random
from collections.abc import Awaitable, Callable
from contextvars import ContextVar, Token
from datetime import UTC, datetime, timedelta
from types import TracebackType
from typing import Any, ParamSpec, Protocol, TypeVar, cast

from pulse._guard import Guard
from pulse._ids import new_span_id, new_trace_id
from pulse._privacy import Masker
from pulse._prompt import NAME_ATTRIBUTE, VERSION_ATTRIBUTE, current_prompt
from pulse._span import KINDS, Span, TraceInfo

logger = logging.getLogger("pulse")

P = ParamSpec("P")
R = TypeVar("R")

_current: ContextVar[Span | None] = ContextVar("pulse_current_span", default=None)

_framework_spans: list[Callable[[], Span | None]] = []

# The API accepts spans that started within the last 7 days; an hour of margin covers clock skew.
_MAX_AGE = timedelta(days=7) - timedelta(hours=1)


class SpanSink(Protocol):
    """Receives finished spans."""

    def enqueue(self, span: dict[str, Any]) -> None: ...


class Tracer:
    """Starts and finishes spans for one configuration."""

    def __init__(
        self,
        sink: SpanSink | None,
        *,
        sample_rate: float,
        capture_content: bool,
        privacy: Masker | None = None,
        guard: Guard | None = None,
    ) -> None:
        self._sink = sink
        self._sample_rate = sample_rate
        self._capture_content = capture_content
        self._privacy = privacy
        self.guard = guard
        """Budget Guard, when Pulse is configured to send and the guard is on."""

    @property
    def recording(self) -> bool:
        """Whether finished spans go anywhere; integrations skip capture work when they do not."""
        return self._sink is not None

    def start(self, name: str, kind: str, trace: TraceInfo | None, parent: Span | None = None) -> Span:
        """Starts a span under ``parent``, or under the current span, whichever is the inner one."""
        parent = _innermost(parent, current_span())
        if parent is None:
            trace_id, parent_id = new_trace_id(), None
            # Sampling is decided once per trace, so a trace is always complete or absent.
            sampled = self._sample_rate >= 1.0 or random.random() < self._sample_rate  # noqa: S311 - not security sensitive
        else:
            trace_id, parent_id, sampled = parent.trace_id, parent.span_id, parent.sampled
            trace = None  # trace-level fields belong to the root span only
        span = Span(
            trace_id=trace_id,
            span_id=new_span_id(),
            parent_span_id=parent_id,
            kind=kind,
            name=name,
            started_at=datetime.now(UTC),
            sampled=sampled,
            # Content is only captured (copied and masked) when the span will be sent.
            capture_content=self._capture_content and sampled and self._sink is not None,
            trace=trace,
            privacy=self._privacy,
        )
        # Only model calls say which prompt they ran with, so a trace shows which call used it.
        if kind == "llm" and (prompt := current_prompt()) is not None:
            span.attributes[NAME_ATTRIBUTE] = prompt.name
            if prompt.version is not None:
                span.attributes[VERSION_ATTRIBUTE] = prompt.version
        if span.sampled and self._sink is not None:
            span.mask_trace()
        return span

    def finish(self, span: Span) -> None:
        span.end()
        if not span.sampled or self._sink is None:
            return
        if datetime.now(UTC) - span.started_at > _MAX_AGE:
            logger.warning("pulse: span %r started more than 7 days ago; the API would reject it", span.name)
            return
        self._sink.enqueue(span.to_wire())


def current_span() -> Span | None:
    """The span active in the current context, if any."""
    span = _current.get()
    for find in _framework_spans:
        span = _innermost(span, find())
    return span


def follow(find: Callable[[], Span | None]) -> None:
    """
    Registers a framework that keeps the running step in a context of its own (see
    ``pulse.langchain``), so that spans the application starts inside a step nest under it.
    """
    if find not in _framework_spans:
        _framework_spans.append(find)


def _innermost(one: Span | None, other: Span | None) -> Span | None:
    """Of two spans running around the same code, the one that started last is inside the other."""
    if one is None or other is None:
        return one or other
    return one if one.order > other.order else other


class SpanScope:
    """``with``/``async with`` block or decorator that runs code inside a span."""

    def __init__(self, tracer: Callable[[], Tracer], name: str | None, kind: str, trace: TraceInfo | None) -> None:
        if kind not in KINDS:
            raise ValueError(f"kind must be one of {sorted(KINDS)}")
        self._tracer = tracer
        self._name = name
        self._kind = kind
        self._trace = trace
        self._span: Span | None = None
        self._token: Token[Span | None] | None = None

    # -- context manager ---------------------------------------------------------------------------

    def __enter__(self) -> Span:
        return self._open()

    def __exit__(self, kind: type[BaseException] | None, error: BaseException | None, tb: TracebackType | None) -> None:
        self._close(error)

    async def __aenter__(self) -> Span:
        return self._open()

    async def __aexit__(
        self, kind: type[BaseException] | None, error: BaseException | None, tb: TracebackType | None
    ) -> None:
        self._close(error)

    # -- decorator -----------------------------------------------------------------------------------

    def __call__(self, function: Callable[P, R]) -> Callable[P, R]:
        name = self._name or function.__qualname__
        trace = dataclasses.replace(self._trace, name=self._trace.name or name) if self._trace is not None else None

        def scope() -> SpanScope:
            # A fresh scope per call: the decorated function may run concurrently.
            return SpanScope(self._tracer, name, self._kind, dataclasses.replace(trace) if trace is not None else None)

        if inspect.iscoroutinefunction(function):
            async_function = cast("Callable[P, Awaitable[Any]]", function)

            @functools.wraps(function)
            async def async_wrapper(*args: P.args, **kwargs: P.kwargs) -> Any:
                async with scope():
                    return await async_function(*args, **kwargs)

            return cast("Callable[P, R]", async_wrapper)

        @functools.wraps(function)
        def wrapper(*args: P.args, **kwargs: P.kwargs) -> R:
            with scope():
                return function(*args, **kwargs)

        return wrapper

    # -- internals: never let an SDK problem reach the application -------------------------------

    def _open(self) -> Span:
        try:
            self._span = self._tracer().start(self._name or "span", self._kind, self._trace)
            self._token = _current.set(self._span)
        except Exception:
            logger.exception("pulse: could not start span %r", self._name)
            self._span = _detached_span(self._name or "span", self._kind)
        return self._span

    def _close(self, error: BaseException | None) -> None:
        span = self._span
        if span is None:
            return
        try:
            if error is not None:
                span.record_error(error)
            if self._token is not None:
                _current.reset(self._token)
            self._tracer().finish(span)
        except Exception:
            logger.exception("pulse: could not finish span %r", span.name)


def _detached_span(name: str, kind: str) -> Span:
    """A span that records into nothing, used when the SDK itself failed."""
    return Span(
        trace_id="0" * 32,
        span_id="0" * 16,
        parent_span_id=None,
        kind=kind,
        name=name,
        started_at=datetime.now(UTC),
        sampled=False,
        capture_content=False,
    )
