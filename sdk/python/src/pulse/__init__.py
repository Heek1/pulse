"""
Pulse: observability for LLM applications.

    import pulse
    pulse.init(api_key="pk_...")            # or set PULSE_API_KEY

    @pulse.trace(name="answer_ticket", user_ref="user-42")
    def answer(ticket: str) -> str:
        with pulse.span("search", kind="retrieval"):
            ...

Until ``init`` is called with an API key, every span is a no-op, so
instrumented code runs unchanged in tests and local scripts. Nothing in this
package ever raises into your application because Pulse is down or misconfigured.
"""

from __future__ import annotations

import atexit
import logging
from collections.abc import Iterable, Mapping
from typing import Any

from pulse._config import Config, from_environment
from pulse._exporter import BatchExporter, Transport
from pulse._span import Span, SpanKind, TraceInfo
from pulse._tracer import SpanScope, Tracer, current_span
from pulse._version import __version__

__all__ = [
    "Client",
    "Config",
    "Span",
    "SpanKind",
    "__version__",
    "current_span",
    "flush",
    "init",
    "shutdown",
    "span",
    "trace",
]

logger = logging.getLogger("pulse")


class Client:
    """One configured connection to Pulse. Most applications use the module-level functions instead."""

    def __init__(self, config: Config, transport: Transport | None = None) -> None:
        self.config = config
        sending = config.enabled and bool(config.api_key)
        self.exporter = (BatchExporter(config, transport) if transport else BatchExporter(config)) if sending else None
        self.tracer = Tracer(self.exporter, sample_rate=config.sample_rate, capture_content=config.capture_content)
        if self.exporter is not None:
            atexit.register(self.shutdown)

    def flush(self, timeout: float | None = None) -> bool:
        """Sends queued spans now; returns ``False`` if the timeout expired first."""
        return self.exporter.flush(timeout) if self.exporter is not None else True

    def shutdown(self) -> None:
        """Flushes and stops the background sender."""
        if self.exporter is not None:
            self.exporter.shutdown()


_client = Client(Config(enabled=False))


def init(
    api_key: str | None = None,
    *,
    endpoint: str | None = None,
    sample_rate: float | None = None,
    capture_content: bool | None = None,
    enabled: bool | None = None,
    transport: Transport | None = None,
    **advanced: Any,
) -> Client:
    """
    Configures Pulse for this process. Arguments override ``PULSE_*`` environment
    variables. Calling ``init`` again replaces the previous configuration.
    """
    global _client
    config = from_environment(
        api_key=api_key,
        endpoint=endpoint,
        sample_rate=sample_rate,
        capture_content=capture_content,
        enabled=enabled,
        **advanced,
    )
    previous, _client = _client, Client(config, transport)
    previous.shutdown()
    if config.enabled and not config.api_key:
        logger.warning("pulse: no API key (set PULSE_API_KEY); spans will not be sent")
    return _client


def trace(
    name: str | None = None,
    *,
    user_ref: str | None = None,
    session_ref: str | None = None,
    tags: Iterable[str] = (),
    metadata: Mapping[str, Any] | None = None,
    kind: SpanKind = "chain",
) -> SpanScope:
    """Starts a trace (a root span) — as a decorator, ``with`` or ``async with`` block."""
    info = TraceInfo(name, user_ref, session_ref, list(tags), dict(metadata or {}))
    return SpanScope(lambda: _client.tracer, name, kind, info)


def span(name: str | None = None, *, kind: SpanKind = "chain") -> SpanScope:
    """Records one step inside the current trace (or starts a trace if there is none)."""
    return SpanScope(lambda: _client.tracer, name, kind, None)


def flush(timeout: float | None = None) -> bool:
    """Sends queued spans now."""
    return _client.flush(timeout)


def shutdown() -> None:
    """Flushes and stops the background sender (also runs automatically at exit)."""
    _client.shutdown()
