"""
``pulse.wrap(client)``: records every model call made through an LLM client object.

The provider SDKs are never imported. A client is recognised by its shape (the
attribute path of its main method), and a transparent proxy intercepts only the
methods listed for that shape; everything else reaches the real client untouched.
The proxy never raises because of Pulse: if recording fails, the call still runs
and returns exactly what the provider SDK returned.
"""

from __future__ import annotations

import functools
import inspect
import logging
import time
from collections.abc import Callable, Mapping
from dataclasses import dataclass, field
from types import TracebackType
from typing import Any, Protocol, TypeVar, cast

from pulse._guard import Decision
from pulse._span import Span
from pulse._tracer import Tracer

logger = logging.getLogger("pulse")

T = TypeVar("T")


class Accumulator(Protocol):
    """Collects the chunks of one streamed response."""

    def add(self, chunk: Any) -> None: ...

    def finish(self, span: Span) -> None: ...


@dataclass(frozen=True, slots=True)
class Operation:
    """How to record one client method."""

    name: str  # OpenTelemetry GenAI operation name: chat, embeddings, generate_content
    request: Callable[[Span, Mapping[str, Any]], None]
    response: Callable[[Span, Any], None]
    stream: Callable[[Mapping[str, Any]], Accumulator | None] = lambda _: None


@dataclass(frozen=True, slots=True)
class Shape:
    """A family of clients that share an API layout (an SDK and its compatible clones)."""

    detect: tuple[str, ...]
    routes: Mapping[tuple[str, ...], Operation]
    rewrap: frozenset[str] = frozenset()
    prefixes: frozenset[tuple[str, ...]] = field(init=False)

    def __post_init__(self) -> None:
        prefixes = {route[:i] for route in self.routes for i in range(1, len(route))}
        object.__setattr__(self, "prefixes", frozenset(prefixes))


_KNOWN_PROVIDERS = {"openai": "openai", "anthropic": "anthropic", "google": "google"}


def wrap(client: T, tracer: Callable[[], Tracer], shapes: tuple[Shape, ...], provider: str | None) -> T:
    if isinstance(client, _ClientProxy):
        return client
    shape = _detect(client, shapes)
    if shape is None:
        logger.warning("pulse: wrap() does not recognise %s; it is returned unchanged", type(client).__qualname__)
        return client
    name = (provider or _provider_of(client)).lower()
    return cast("T", _ClientProxy(client, _Router(shape, name, tracer), ()))


def _detect(client: Any, shapes: tuple[Shape, ...]) -> Shape | None:
    for shape in shapes:
        try:
            target = client
            for name in shape.detect:
                target = getattr(target, name)
            if callable(target):
                return shape
        except Exception:  # noqa: BLE001, S112 - an attribute that raises simply means "not this shape"
            continue
    return None


def _provider_of(client: Any) -> str:
    root = type(client).__module__.split(".", 1)[0]
    return _KNOWN_PROVIDERS.get(root, root)


@dataclass(frozen=True, slots=True)
class _Router:
    shape: Shape
    provider: str
    tracer: Callable[[], Tracer]

    def resolve(self, path: tuple[str, ...], value: Any) -> Any:
        operation = self.shape.routes.get(path)
        if operation is not None and callable(value):
            return _instrument(value, operation, self)
        if path in self.shape.prefixes:
            return _ClientProxy(value, self, path)
        if len(path) == 1 and path[0] in self.shape.rewrap and callable(value):
            return _rewrapping(value, self)
        return value


class _ClientProxy:
    """Looks and behaves like the wrapped client; only the routed methods are instrumented."""

    __slots__ = ("_pulse_path", "_pulse_router", "_pulse_target")

    def __init__(self, target: Any, router: _Router, path: tuple[str, ...]) -> None:
        object.__setattr__(self, "_pulse_target", target)
        object.__setattr__(self, "_pulse_router", router)
        object.__setattr__(self, "_pulse_path", path)

    def __getattr__(self, name: str) -> Any:
        if name.startswith("_pulse_"):
            raise AttributeError(name)
        value = getattr(self._pulse_target, name)
        return self._pulse_router.resolve((*self._pulse_path, name), value)

    def __setattr__(self, name: str, value: Any) -> None:
        setattr(self._pulse_target, name, value)

    def __delattr__(self, name: str) -> None:
        delattr(self._pulse_target, name)

    def __dir__(self) -> list[str]:
        return dir(self._pulse_target)

    def __repr__(self) -> str:
        return f"pulse.wrap({self._pulse_target!r})"

    def __enter__(self) -> Any:
        entered = self._pulse_target.__enter__()
        return self if entered is self._pulse_target else entered

    def __exit__(self, kind: type[BaseException] | None, error: BaseException | None, tb: TracebackType | None) -> Any:
        return self._pulse_target.__exit__(kind, error, tb)

    async def __aenter__(self) -> Any:
        entered = await self._pulse_target.__aenter__()
        return self if entered is self._pulse_target else entered

    async def __aexit__(
        self, kind: type[BaseException] | None, error: BaseException | None, tb: TracebackType | None
    ) -> Any:
        return await self._pulse_target.__aexit__(kind, error, tb)


def _rewrapping(method: Callable[..., Any], router: _Router) -> Callable[..., Any]:
    """``with_options()`` and ``copy()`` return a new client, which stays instrumented."""

    @functools.wraps(method)
    def call(*args: Any, **kwargs: Any) -> Any:
        result = method(*args, **kwargs)
        return _ClientProxy(result, router, ()) if _detect(result, (router.shape,)) else result

    return call


# -- one call ------------------------------------------------------------------------------------


@dataclass(slots=True)
class _Call:
    tracer: Tracer
    span: Span
    operation: Operation
    started: float


def _instrument(method: Callable[..., Any], operation: Operation, router: _Router) -> Callable[..., Any]:
    @functools.wraps(method)
    def call(*args: Any, **kwargs: Any) -> Any:
        decision = _decide(router, kwargs)
        if decision is not None and decision.model is not None:
            kwargs = {**kwargs, "model": decision.model}
        record = _start(operation, router, kwargs, decision)
        if decision is not None and decision.error is not None:
            if record is not None:
                _end(record, decision.error)
            if inspect.iscoroutinefunction(method):
                return _raise(decision.error)
            raise decision.error
        try:
            result = method(*args, **kwargs)
        except BaseException as error:
            if record is not None:
                _end(record, error)
            raise
        if record is None:
            return result
        if inspect.isawaitable(result):
            # Async clients return a coroutine (sometimes from a plain function), so the
            # result decides, not the method.
            return _complete_async(result, record, kwargs)
        return _complete(result, record, kwargs)

    return call


def _decide(router: _Router, kwargs: Mapping[str, Any]) -> Decision | None:
    """What Budget Guard does to this call; ``None`` when it runs as asked (or the guard fails)."""
    try:
        guard = router.tracer().guard
        if guard is None:
            return None
        model = kwargs.get("model")
        return guard.decide(router.provider, model if isinstance(model, str) else None)
    except Exception:
        logger.exception("pulse: Budget Guard could not decide on a call; it runs as asked")
        return None


async def _raise(error: BaseException) -> Any:
    raise error


def _start(
    operation: Operation, router: _Router, kwargs: Mapping[str, Any], decision: Decision | None = None
) -> _Call | None:
    try:
        tracer = router.tracer()
        if not tracer.recording:
            return None
        span = tracer.start(operation.name, "llm", None)
        if not span.sampled:
            return None
        span.provider = router.provider
        operation.request(span, kwargs)
        if span.model:
            span.name = f"{operation.name} {span.model}"
        if decision is not None:
            decision.annotate(span.set_attribute)
        return _Call(tracer, span, operation, time.perf_counter())
    except Exception:
        logger.exception("pulse: could not record a %s call", operation.name)
        return None


def _complete(result: Any, record: _Call, kwargs: Mapping[str, Any]) -> Any:
    accumulator = _accumulator(record, kwargs)
    if accumulator is not None and hasattr(result, "__next__"):
        return _Stream(result, record, accumulator)
    _respond(record, result)
    _end(record, None)
    return result


async def _complete_async(awaitable: Any, record: _Call, kwargs: Mapping[str, Any]) -> Any:
    try:
        result = await awaitable
    except BaseException as error:
        _end(record, error)
        raise
    accumulator = _accumulator(record, kwargs)
    if accumulator is not None and hasattr(result, "__anext__"):
        return _AsyncStream(result, record, accumulator)
    _respond(record, result)
    _end(record, None)
    return result


def _accumulator(record: _Call, kwargs: Mapping[str, Any]) -> Accumulator | None:
    try:
        return record.operation.stream(kwargs)
    except Exception:
        logger.exception("pulse: could not prepare to record a stream")
        return None


def _respond(record: _Call, response: Any) -> None:
    try:
        record.operation.response(record.span, response)
    except Exception:
        logger.exception("pulse: could not read a %s response", record.operation.name)


def _end(record: _Call, error: BaseException | None) -> None:
    try:
        if error is not None:
            record.span.record_error(error)
        record.tracer.finish(record.span)
    except Exception:
        logger.exception("pulse: could not finish a %s span", record.operation.name)


# -- streams -------------------------------------------------------------------------------------


class _StreamBase:
    """Records a streamed response while handing every chunk through unchanged."""

    __slots__ = ("_pulse_accumulator", "_pulse_done", "_pulse_first", "_pulse_record", "_pulse_stream")

    def __init__(self, stream: Any, record: _Call, accumulator: Accumulator) -> None:
        self._pulse_stream = stream
        self._pulse_record = record
        self._pulse_accumulator = accumulator
        self._pulse_first = True
        self._pulse_done = False
        record.span.set_attribute("pulse.stream", True)

    def __getattr__(self, name: str) -> Any:
        if name.startswith("_pulse_"):
            raise AttributeError(name)
        return getattr(self._pulse_stream, name)

    def __del__(self) -> None:
        # A stream abandoned without being closed still produces its span.
        self._pulse_finish(None, complete=False)

    def _pulse_observe(self, chunk: Any) -> None:
        try:
            if self._pulse_first:
                self._pulse_first = False
                elapsed = (time.perf_counter() - self._pulse_record.started) * 1000
                self._pulse_record.span.set_attribute("pulse.time_to_first_token_ms", round(elapsed, 1))
            self._pulse_accumulator.add(chunk)
        except Exception:
            logger.exception("pulse: could not read a stream chunk")

    def _pulse_finish(self, error: BaseException | None, *, complete: bool) -> None:
        if getattr(self, "_pulse_done", True):
            return
        self._pulse_done = True
        try:
            self._pulse_accumulator.finish(self._pulse_record.span)
            if not complete and error is None:
                self._pulse_record.span.set_attribute("pulse.stream.incomplete", True)
        except Exception:
            logger.exception("pulse: could not read a streamed response")
        _end(self._pulse_record, error)


class _Stream(_StreamBase):
    __slots__ = ("_pulse_iterator",)

    def __init__(self, stream: Any, record: _Call, accumulator: Accumulator) -> None:
        super().__init__(stream, record, accumulator)
        self._pulse_iterator = iter(stream)

    def __iter__(self) -> _Stream:
        return self

    def __next__(self) -> Any:
        try:
            chunk = next(self._pulse_iterator)
        except StopIteration:
            self._pulse_finish(None, complete=True)
            raise
        except BaseException as error:
            self._pulse_finish(error, complete=False)
            raise
        self._pulse_observe(chunk)
        return chunk

    def __enter__(self) -> _Stream:
        enter = getattr(self._pulse_stream, "__enter__", None)
        if enter is not None:
            enter()
        return self

    def __exit__(self, kind: type[BaseException] | None, error: BaseException | None, tb: TracebackType | None) -> Any:
        self._pulse_finish(error, complete=False)
        exit_ = getattr(self._pulse_stream, "__exit__", None)
        return exit_(kind, error, tb) if exit_ is not None else None

    def close(self) -> None:
        self._pulse_finish(None, complete=False)
        self._pulse_stream.close()


class _AsyncStream(_StreamBase):
    __slots__ = ("_pulse_iterator",)

    def __init__(self, stream: Any, record: _Call, accumulator: Accumulator) -> None:
        super().__init__(stream, record, accumulator)
        self._pulse_iterator = stream.__aiter__()

    def __aiter__(self) -> _AsyncStream:
        return self

    async def __anext__(self) -> Any:
        try:
            chunk = await self._pulse_iterator.__anext__()
        except StopAsyncIteration:
            self._pulse_finish(None, complete=True)
            raise
        except BaseException as error:
            self._pulse_finish(error, complete=False)
            raise
        self._pulse_observe(chunk)
        return chunk

    async def __aenter__(self) -> _AsyncStream:
        enter = getattr(self._pulse_stream, "__aenter__", None)
        if enter is not None:
            await enter()
        return self

    async def __aexit__(
        self, kind: type[BaseException] | None, error: BaseException | None, tb: TracebackType | None
    ) -> Any:
        self._pulse_finish(error, complete=False)
        exit_ = getattr(self._pulse_stream, "__aexit__", None)
        return await exit_(kind, error, tb) if exit_ is not None else None

    async def close(self) -> None:
        self._pulse_finish(None, complete=False)
        await self._pulse_stream.close()

    async def aclose(self) -> None:
        self._pulse_finish(None, complete=False)
        await self._pulse_stream.aclose()
