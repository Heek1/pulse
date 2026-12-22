"""
Pulse: observability for LLM applications.

    import pulse
    pulse.init(api_key="pk_...")            # or set PULSE_API_KEY

    client = pulse.wrap(OpenAI())           # also Anthropic and Google Gen AI clients

    @pulse.trace(name="answer_ticket", user_ref="user-42")
    def answer(ticket: str) -> str:
        with pulse.span("search", kind="retrieval"):
            ...
        with pulse.prompt("answer_ticket", version="4"):
            return client.chat.completions.create(...)

    pulse.feedback(trace_id, "up")          # what the user thought of the answer

Until ``init`` is called with an API key, every span is a no-op, so
instrumented code runs unchanged in tests and local scripts. Nothing in this
package ever raises into your application because Pulse is down or misconfigured.
"""

from __future__ import annotations

import atexit
import logging
from collections.abc import Iterable, Mapping
from typing import Any, TypeVar

from pulse import _feedback, _privacy, _wrap
from pulse._config import Config, from_environment, is_sendable_api_key
from pulse._exporter import BatchExporter, Transport
from pulse._feedback import FeedbackRating
from pulse._guard import BudgetExceeded, Guard, GuardFetch
from pulse._privacy import PrivacyShield
from pulse._prompt import PromptScope, make
from pulse._providers import SHAPES
from pulse._span import Span, SpanKind, TraceInfo
from pulse._tracer import SpanScope, Tracer, current_span
from pulse._version import __version__

__all__ = [
    "BudgetExceeded",
    "Client",
    "Config",
    "FeedbackRating",
    "PrivacyShield",
    "Span",
    "SpanKind",
    "__version__",
    "current_span",
    "current_trace_id",
    "feedback",
    "flush",
    "init",
    "prompt",
    "shutdown",
    "span",
    "trace",
    "wrap",
]

logger = logging.getLogger("pulse")

T = TypeVar("T")


class Client:
    """One configured connection to Pulse. Most applications use the module-level functions instead."""

    def __init__(
        self, config: Config, transport: Transport | None = None, guard_fetch: GuardFetch | None = None
    ) -> None:
        self.config = config
        # A key a server would refuse in a header is not sent at all; init() says why.
        sending = config.enabled and config.api_key is not None and is_sendable_api_key(config.api_key)
        self.exporter = (BatchExporter(config, transport) if transport else BatchExporter(config)) if sending else None
        self.guard = (
            Guard(
                config.guard_url,
                config.api_key or "",
                on_error="closed" if config.guard_on_error == "closed" else "open",
                timeout=min(config.request_timeout, 5.0),
                fetch=guard_fetch,
            )
            if sending and config.guard
            else None
        )
        self._masker = _privacy.build(config.privacy, key=config.privacy_key, api_key=config.api_key)
        self.tracer = Tracer(
            self.exporter,
            sample_rate=config.sample_rate,
            capture_content=config.capture_content,
            privacy=self._masker,
            guard=self.guard,
        )
        if self.guard is not None:
            self.guard.start()
        if self.exporter is not None:
            atexit.register(self.shutdown)

    def feedback(self, trace_id: str | None, rating: FeedbackRating, *, comment: str | None = None) -> None:
        """Queues what a person thought of a trace's answer; see :func:`pulse.feedback`."""
        if self.exporter is None:
            return
        try:
            body = _feedback.make(
                trace_id, rating, comment, masking=self._masker, capture_content=self.config.capture_content
            )
            if body is not None:
                self.exporter.enqueue_feedback(body)
        except Exception:
            logger.exception("pulse: could not send feedback")

    def flush(self, timeout: float | None = None) -> bool:
        """Sends queued spans and feedback now; returns ``False`` if the timeout expired first."""
        return self.exporter.flush(timeout) if self.exporter is not None else True

    def shutdown(self) -> None:
        """Flushes and stops the background sender and the guard's refresh."""
        if self.guard is not None:
            self.guard.stop()
        if self.exporter is not None:
            self.exporter.shutdown()


_client = Client(Config(enabled=False))


def init(
    api_key: str | None = None,
    *,
    endpoint: str | None = None,
    sample_rate: float | None = None,
    capture_content: bool | None = None,
    privacy: bool | PrivacyShield | None = None,
    enabled: bool | None = None,
    guard: bool | None = None,
    guard_on_error: str | None = None,
    transport: Transport | None = None,
    guard_fetch: GuardFetch | None = None,
    **advanced: Any,
) -> Client:
    """
    Configures Pulse for this process. Arguments override ``PULSE_*`` environment
    variables. Calling ``init`` again replaces the previous configuration.

    Privacy Shield is on by default: emails, phone numbers, IBANs, card numbers, API
    keys and JWTs in captured content are replaced by stable placeholders before they
    leave the process. Pass ``privacy=PrivacyShield(...)`` to tune it, or ``False``.

    Budget Guard is on too: the project's budget state is fetched in the background
    every 30 seconds, and once a budget is used up, wrapped clients apply the policy
    chosen in the dashboard (warn, switch to a cheaper model, or raise
    :class:`BudgetExceeded`). If Pulse cannot be reached, calls run as usual unless
    ``guard_on_error="closed"``. ``guard=False`` turns it off.
    """
    global _client
    config = from_environment(
        api_key=api_key,
        endpoint=endpoint,
        sample_rate=sample_rate,
        capture_content=capture_content,
        privacy=privacy,
        enabled=enabled,
        guard=guard,
        guard_on_error=guard_on_error,
        **advanced,
    )
    previous, _client = _client, Client(config, transport, guard_fetch)
    previous.shutdown()
    if config.enabled and config.api_key is None:
        logger.warning("pulse: no API key (set PULSE_API_KEY); spans will not be sent")
    elif config.enabled and config.api_key is not None and not is_sendable_api_key(config.api_key):
        # Never log the key itself: it is a secret.
        logger.warning(
            "pulse: the API key contains spaces or invisible characters, often left by copying "
            "and pasting; copy it again. Spans will not be sent"
        )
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


def prompt(name: str, *, version: str | int | None = None) -> PromptScope:
    """
    Marks the model calls made inside the block as made with prompt ``name``, at
    ``version`` if given — as a ``with`` or ``async with`` block or a decorator. The
    dashboard then compares the versions of a prompt: cost, latency, errors and eval
    pass rates.

    ``name`` names a template, such as ``"answer_ticket"``, and ``version`` a
    version of it, such as ``"4"``, ``"2026-12-18"`` or ``"prod"``. Both are labels
    from your code, stored as sent: never put users' data in them, and do not
    make the version change on every call. Only ``llm`` spans get them; the
    innermost block wins. A name that is not 1 to 128 characters of text, or a
    version that is neither up to 64 characters nor a whole number, is left out
    with a warning instead of raising.
    """
    return PromptScope(make(name, version))


def wrap(client: T, *, provider: str | None = None) -> T:
    """
    Records every model call made through ``client`` as an ``llm`` span: model, token
    counts, latency, time to first token for streams, and (with content capture on)
    the prompt and the answer. Supports OpenAI (chat completions, responses,
    embeddings), Anthropic (messages) and Google Gen AI (generate_content), sync and
    async, streamed or not, plus clients with the same API layout (pass ``provider``).

    The returned object behaves like ``client``. A client Pulse does not recognise is
    returned unchanged. ``wrap`` can be called before ``init``.
    """
    return _wrap.wrap(client, lambda: _client.tracer, SHAPES, provider)


def current_trace_id() -> str | None:
    """
    The id of the trace that is running, to hand out with its answer so that
    :func:`feedback` can say later what the user thought of it. ``None`` outside a trace,
    and when the trace is not recorded: Pulse is off, or sampling left it out.
    """
    span = current_span()
    return span.trace_id if span is not None and span.sampled and _client.tracer.recording else None


def feedback(trace_id: str | None, rating: FeedbackRating, *, comment: str | None = None) -> None:
    """
    Tells Pulse what a person thought of an answer: ``"up"`` or ``"down"``, with an
    optional ``comment``. A trace has one feedback, so sending another replaces it, and
    ``"none"`` takes it back.

    ``trace_id`` is what :func:`current_trace_id` returned while the answer was made; it
    can have been to the user's browser and back, and ``None`` does nothing. Call this on
    your server, never with an API key in a page or an app.

    The comment is masked by Privacy Shield, cut to 2,000 characters, and left out when
    content capture is off. Sending happens in the background, like spans: this returns
    at once, and a value Pulse cannot use is a warning in the log, never an exception.
    """
    _client.feedback(trace_id, rating, comment=comment)


def flush(timeout: float | None = None) -> bool:
    """Sends queued spans and feedback now."""
    return _client.flush(timeout)


def shutdown() -> None:
    """Flushes and stops the background sender (also runs automatically at exit)."""
    _client.shutdown()
