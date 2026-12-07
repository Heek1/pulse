"""
Budget Guard: the project's budget state, fetched in the background and applied
to model calls (docs/decisions/0026).

A call never waits for Pulse. The state is fetched by a daemon thread every
``refreshSeconds`` (30 by default) and a call reads the last answer. A policy
applies only while a budget is exceeded:

* ``warn``: the call runs; a warning is logged and the span is marked.
* ``downgrade``: the call goes to the configured cheaper model of the same
  provider; a model without a pair is only warned about.
* ``block``: :class:`BudgetExceeded` is raised instead of calling the provider.

Until the first answer, and whenever Pulse cannot be reached, nothing is applied
(fail open). With ``guard_on_error="closed"`` an unreachable Pulse counts as an
exceeded budget: the last policy seen is applied, or ``block`` if none was.
"""

from __future__ import annotations

import json
import logging
import random
import re
import threading
import time
import urllib.error
import urllib.request
from collections.abc import Callable, Mapping
from dataclasses import dataclass
from typing import Any, Literal

from pulse._version import __version__

logger = logging.getLogger("pulse")

GuardFetch = Callable[[str, Mapping[str, str], float], tuple[int, bytes]]
"""Sends ``GET url`` with the headers and returns the status code and body."""

Action = Literal["warn", "downgrade", "block"]

_MAX_BODY = 64 * 1024
_MIN_REFRESH, _MAX_REFRESH, _DEFAULT_REFRESH = 5.0, 300.0, 30.0
# An answer older than this many refresh intervals is no longer trusted.
_STALE_AFTER = 3
# The same warning is logged at most once per this many seconds.
_WARN_EVERY = 60.0
# A model id with a date at the end: gpt-4.1-2025-04-14, claude-sonnet-4-5-20250929.
_DATED = re.compile(r"-(\d{4}-\d{2}-\d{2}|\d{8})$")


def urllib_fetch(url: str, headers: Mapping[str, str], timeout: float) -> tuple[int, bytes]:
    """The default fetch: the standard library, no dependencies."""
    request = urllib.request.Request(url, headers=dict(headers), method="GET")  # noqa: S310 - scheme validated in Config
    try:
        with urllib.request.urlopen(request, timeout=timeout) as response:  # noqa: S310
            return response.status, response.read(_MAX_BODY)
    except urllib.error.HTTPError as error:
        error.close()
        return error.code, b""


class BudgetExceeded(Exception):  # noqa: N818 - the name the brief and the docs use
    """
    Raised by a wrapped client instead of calling the model, when the project's
    budget is used up and its Budget Guard policy is ``block``. Catch it to fall
    back, queue the work, or tell the user.
    """

    def __init__(
        self,
        *,
        provider: str,
        model: str | None,
        period: str | None,
        spent_usd: float | None,
        limit_usd: float | None,
        unreachable: bool = False,
    ) -> None:
        self.provider = provider
        self.model = model
        self.period = period
        self.spent_usd = spent_usd
        self.limit_usd = limit_usd
        self.unreachable = unreachable
        target = f"{provider}/{model}" if model else provider
        if unreachable:
            reason = "Pulse could not be reached and guard_on_error is 'closed'"
        else:
            budget = {"day": "daily budget", "month": "monthly budget"}.get(period or "", "budget")
            limit = f" of ${limit_usd:,.2f}" if limit_usd is not None else ""
            spent = f" (${spent_usd:,.2f} spent)" if spent_usd is not None else ""
            reason = f"the {budget}{limit} is used up{spent}"
        super().__init__(f"Pulse Budget Guard: {reason}, so {target} was not called.")


@dataclass(frozen=True, slots=True)
class Decision:
    """What the guard does to one call."""

    action: Action
    reason: Literal["exceeded", "unreachable"]
    period: str | None = None
    # downgrade: the model to call instead, and the one the app asked for
    model: str | None = None
    requested_model: str | None = None
    # block: what to raise
    error: BudgetExceeded | None = None

    def annotate(self, set_attribute: Callable[[str, Any], None]) -> None:
        """Marks the call's span."""
        set_attribute("pulse.guard.action", self.action)
        set_attribute("pulse.guard.reason", self.reason)
        if self.period is not None:
            set_attribute("pulse.guard.period", self.period)
        if self.requested_model is not None:
            set_attribute("pulse.guard.requested_model", self.requested_model)


@dataclass(frozen=True, slots=True)
class GuardState:
    """An answer of ``GET /v1/guard``."""

    active: bool
    state: str = "ok"
    period: str | None = None
    policy: str | None = None
    spent_usd: float | None = None
    limit_usd: float | None = None
    downgrades: tuple[tuple[str, str, str], ...] = ()
    refresh_seconds: float = _DEFAULT_REFRESH

    @staticmethod
    def parse(body: bytes) -> GuardState | None:
        """The state in a response body, or ``None`` if it is not one."""
        try:
            data = json.loads(body)
        except (ValueError, UnicodeDecodeError):
            return None
        if not isinstance(data, dict) or not isinstance(data.get("active"), bool):
            return None
        pairs = tuple(
            (pair["provider"], pair["from"], pair["to"])
            for pair in data.get("downgrades") or []
            if isinstance(pair, dict) and all(isinstance(pair.get(key), str) for key in ("provider", "from", "to"))
        )
        refresh = data.get("refreshSeconds")
        return GuardState(
            active=data["active"],
            state=_text(data.get("state")) or "ok",
            period=_text(data.get("period")),
            policy=_text(data.get("policy")),
            spent_usd=_number(data.get("spentUsd")),
            limit_usd=_number(data.get("limitUsd")),
            downgrades=pairs,
            refresh_seconds=(
                min(_MAX_REFRESH, max(_MIN_REFRESH, float(refresh)))
                if isinstance(refresh, int | float) and not isinstance(refresh, bool)
                else _DEFAULT_REFRESH
            ),
        )


class Guard:
    """Keeps the project's guard state fresh in the background and decides what to do with each call."""

    def __init__(
        self,
        url: str,
        api_key: str,
        *,
        on_error: Literal["open", "closed"] = "open",
        timeout: float = 5.0,
        fetch: GuardFetch | None = None,
        clock: Callable[[], float] = time.monotonic,
    ) -> None:
        self._url = url
        self._headers = {
            "Authorization": f"Bearer {api_key}",
            "Accept": "application/json",
            "User-Agent": f"pulse-llm-python/{__version__}",
        }
        self._on_error = on_error
        self._timeout = timeout
        # Looked up when the guard is made, so tests can replace the module's default.
        self._fetch = fetch if fetch is not None else urllib_fetch
        self._clock = clock
        self._lock = threading.Lock()
        self._state: GuardState | None = None
        self._fetched_at: float | None = None
        self._failures = 0
        self._refused_logged = False
        self._warned_at: dict[str, float] = {}
        self._stop = threading.Event()
        self._thread: threading.Thread | None = None

    def start(self) -> None:
        """Starts the background refresh; the first fetch happens at once."""
        if self._thread is None:
            self._thread = threading.Thread(target=self._run, name="pulse-guard", daemon=True)
            self._thread.start()

    def stop(self) -> None:
        self._stop.set()

    @property
    def state(self) -> GuardState | None:
        """The last answer, if any."""
        with self._lock:
            return self._state

    def refresh(self) -> bool:
        """Fetches the state once. Returns whether Pulse answered; never raises."""
        try:
            status, body = self._fetch(self._url, self._headers, self._timeout)
            state = GuardState.parse(body) if status == 200 else None
        except Exception as error:  # noqa: BLE001 - network errors of any kind mean "unreachable"
            logger.debug("pulse: could not fetch the budget guard state (%s)", error)
            status, state = 0, None
        with self._lock:
            if state is not None:
                self._state, self._fetched_at, self._failures = state, self._clock(), 0
                return True
            self._failures += 1
        if status in (401, 403) and not self._refused_logged:
            self._refused_logged = True
            logger.warning("pulse: Pulse refused the API key when reading the budget guard state (HTTP %d)", status)
        elif status not in (0, 401, 403):
            logger.debug("pulse: the budget guard state request answered HTTP %d", status)
        return False

    def decide(self, provider: str, model: str | None) -> Decision | None:
        """What to do with a call to ``provider``/``model``: ``None`` to let it run as asked."""
        with self._lock:
            state, fetched_at, failures = self._state, self._fetched_at, self._failures
        interval = state.refresh_seconds if state is not None else _DEFAULT_REFRESH
        stale = fetched_at is None or self._clock() - fetched_at > _STALE_AFTER * interval
        if stale:
            if failures == 0 or self._on_error == "open":
                return None  # not answered yet, or fail open
            policy = state.policy if state is not None and state.active and state.policy else "block"
            return self._act(policy, "unreachable", provider, model, state)
        if state is None or not state.active or state.state != "exceeded":
            return None
        return self._act(state.policy or "warn", "exceeded", provider, model, state)

    def _act(
        self,
        policy: str,
        reason: Literal["exceeded", "unreachable"],
        provider: str,
        model: str | None,
        state: GuardState | None,
    ) -> Decision:
        """Applies ``policy``; ``state`` is the last answer, which is out of date when Pulse is unreachable."""
        current = state if reason == "exceeded" else None
        period = current.period if current is not None else None
        if policy == "block":
            error = BudgetExceeded(
                provider=provider,
                model=model,
                period=period,
                spent_usd=current.spent_usd if current is not None else None,
                limit_usd=current.limit_usd if current is not None else None,
                unreachable=current is None,
            )
            return Decision("block", reason, period, error=error)
        why = _why(current)
        if policy == "downgrade" and model is not None and state is not None:
            cheaper = _replacement(provider, model, state.downgrades)
            if cheaper is not None:
                self._warn(
                    f"downgrade:{provider}/{model}", "%s; calling %s/%s instead of %s", why, provider, cheaper, model
                )
                return Decision("downgrade", reason, period, model=cheaper, requested_model=model)
        self._warn(f"warn:{reason}", "%s; calls continue", why)
        return Decision("warn", reason, period)

    def _warn(self, key: str, message: str, *args: object) -> None:
        now = self._clock()
        with self._lock:
            last = self._warned_at.get(key)
            if last is not None and now - last < _WARN_EVERY:
                return
            self._warned_at[key] = now
        logger.warning("pulse: " + message, *args)

    def _run(self) -> None:
        while not self._stop.is_set():
            answered = self.refresh()
            state = self.state
            interval = state.refresh_seconds if state is not None else _DEFAULT_REFRESH
            if not answered:
                interval = min(interval, 2.0 ** min(self._failures, 5))
            # A little jitter keeps many processes from asking at the same instant.
            self._stop.wait(interval * (0.9 + random.random() * 0.2))  # noqa: S311 - not security sensitive


def _replacement(provider: str, model: str, pairs: tuple[tuple[str, str, str], ...]) -> str | None:
    """The cheaper model paired with ``model``, matching dated ids and Gemini's ``models/`` prefix too."""
    prefix = "models/" if model.startswith("models/") else ""
    bare = model[len(prefix) :]
    undated = _DATED.sub("", bare)
    for pair_provider, source, target in pairs:
        if pair_provider == provider.lower() and source in (bare, undated):
            return prefix + target
    return None


def _why(state: GuardState | None) -> str:
    if state is None:
        return "Pulse cannot be reached and guard_on_error is 'closed'"
    budget = {"day": "the daily budget", "month": "the monthly budget"}.get(state.period or "", "the budget")
    limit = f" of ${state.limit_usd:,.2f}" if state.limit_usd is not None else ""
    return f"{budget}{limit} is used up"


def _text(value: object) -> str | None:
    return value if isinstance(value, str) and value else None


def _number(value: object) -> float | None:
    return float(value) if isinstance(value, int | float) and not isinstance(value, bool) else None
