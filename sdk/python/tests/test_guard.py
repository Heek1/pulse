from __future__ import annotations

import json
import logging
from collections.abc import Iterator, Mapping
from typing import Any

import pytest

import pulse
from pulse._config import from_environment
from pulse._guard import BudgetExceeded, Guard, GuardState

from .conftest import FakeTransport, sent
from .fakes import AsyncOpenAI, OpenAI, load, run

QUESTION = [{"role": "user", "content": "Where is my order A-1?"}]
PAIRS = [
    {"provider": "openai", "from": "gpt-4.1", "to": "gpt-4.1-mini"},
    {"provider": "anthropic", "from": "claude-sonnet-4-5", "to": "claude-haiku-4-5"},
    {"provider": "google", "from": "gemini-2.5-pro", "to": "gemini-2.5-flash"},
]


def state(**fields: Any) -> bytes:
    body = {
        "active": True,
        "state": "exceeded",
        "period": "day",
        "policy": "block",
        "spentUsd": 25.37,
        "limitUsd": 25,
        "downgrades": PAIRS,
        "evaluatedAt": "2026-12-06T12:00:30+00:00",
        "refreshSeconds": 30,
    }
    body.update(fields)
    return json.dumps(body).encode()


class FakeFetch:
    """Answers the guard's requests from a script, repeating the last answer."""

    def __init__(self, *answers: tuple[int, bytes] | Exception) -> None:
        self.answers = list(answers)
        self.requests: list[tuple[str, dict[str, str]]] = []

    def __call__(self, url: str, headers: Mapping[str, str], timeout: float) -> tuple[int, bytes]:
        self.requests.append((url, dict(headers)))
        answer = self.answers.pop(0) if len(self.answers) > 1 else self.answers[0]
        if isinstance(answer, Exception):
            raise answer
        return answer


class Clock:
    def __init__(self) -> None:
        self.now = 1000.0

    def __call__(self) -> float:
        return self.now


def guard(*answers: tuple[int, bytes] | Exception, on_error: str = "open", clock: Clock | None = None) -> Guard:
    return Guard(
        "https://pulse.test/v1/guard",
        "pk_test",
        on_error="closed" if on_error == "closed" else "open",
        fetch=FakeFetch(*answers),
        clock=clock or Clock(),
    )


# -- the state -------------------------------------------------------------------------------------


def test_the_state_is_read_leniently() -> None:
    parsed = GuardState.parse(state(refreshSeconds=1))
    assert parsed is not None
    assert (parsed.active, parsed.state, parsed.period, parsed.policy) == (True, "exceeded", "day", "block")
    assert (parsed.spent_usd, parsed.limit_usd) == (25.37, 25.0)
    assert parsed.downgrades[0] == ("openai", "gpt-4.1", "gpt-4.1-mini")
    assert parsed.refresh_seconds == 5.0  # never more often than every 5 seconds

    assert GuardState.parse(b"not json") is None
    assert GuardState.parse(b"[]") is None
    assert GuardState.parse(b'{"state":"exceeded"}') is None
    odd = GuardState.parse(
        b'{"active":true,"downgrades":[{"provider":"openai"},7],"refreshSeconds":"soon","spentUsd":true}'
    )
    assert odd is not None
    assert (odd.downgrades, odd.refresh_seconds, odd.spent_usd, odd.state) == ((), 30.0, None, "ok")


# -- decisions ------------------------------------------------------------------------------------


def test_nothing_is_applied_before_the_first_answer_or_while_the_budget_holds() -> None:
    assert guard((200, state())).decide("openai", "gpt-4.1") is None  # not fetched yet

    for answer in (state(active=False), state(state="ok"), state(state="nearing")):
        quiet = guard((200, answer))
        assert quiet.refresh()
        assert quiet.decide("openai", "gpt-4.1") is None


def test_block_raises_a_clear_error_the_app_can_catch() -> None:
    blocking = guard((200, state()))
    blocking.refresh()

    decision = blocking.decide("openai", "gpt-4.1")

    assert decision is not None
    assert (decision.action, decision.reason, decision.period) == ("block", "exceeded", "day")
    error = decision.error
    assert isinstance(error, BudgetExceeded)
    assert str(error) == (
        "Pulse Budget Guard: the daily budget of $25.00 is used up ($25.37 spent), so openai/gpt-4.1 was not called."
    )
    assert (error.provider, error.model, error.period, error.spent_usd, error.limit_usd) == (
        "openai",
        "gpt-4.1",
        "day",
        25.37,
        25.0,
    )


@pytest.mark.parametrize(
    ("provider", "model", "cheaper"),
    [
        ("openai", "gpt-4.1", "gpt-4.1-mini"),
        ("openai", "gpt-4.1-2025-04-14", "gpt-4.1-mini"),
        ("anthropic", "claude-sonnet-4-5-20250929", "claude-haiku-4-5"),
        ("google", "models/gemini-2.5-pro", "models/gemini-2.5-flash"),
    ],
)
def test_downgrade_calls_the_paired_cheaper_model(provider: str, model: str, cheaper: str) -> None:
    downgrading = guard((200, state(policy="downgrade", period="month")))
    downgrading.refresh()

    decision = downgrading.decide(provider, model)

    assert decision is not None
    assert (decision.action, decision.model, decision.requested_model, decision.period) == (
        "downgrade",
        cheaper,
        model,
        "month",
    )


@pytest.mark.parametrize(("provider", "model"), [("openai", "gpt-5"), ("azure", "gpt-4.1"), ("openai", None)])
def test_a_model_without_a_pair_is_only_warned_about(provider: str, model: str | None) -> None:
    downgrading = guard((200, state(policy="downgrade")))
    downgrading.refresh()

    decision = downgrading.decide(provider, model)

    assert decision is not None
    assert (decision.action, decision.model, decision.error) == ("warn", None, None)


def test_warnings_are_logged_at_most_once_a_minute(caplog: pytest.LogCaptureFixture) -> None:
    clock = Clock()
    warning = guard((200, state(policy="warn", period="month", limitUsd=400)), clock=clock)
    warning.refresh()

    with caplog.at_level(logging.WARNING, logger="pulse"):
        for _ in range(3):
            assert warning.decide("openai", "gpt-4.1") is not None
        clock.now += 61
        warning.refresh()
        warning.decide("openai", "gpt-4.1")

    messages = [record.getMessage() for record in caplog.records]
    assert messages == ["pulse: the monthly budget of $400.00 is used up; calls continue"] * 2


def test_an_unreachable_pulse_fails_open_by_default() -> None:
    clock = Clock()
    unreachable = guard((200, state()), OSError("connection refused"), clock=clock)
    unreachable.refresh()
    assert unreachable.decide("openai", "gpt-4.1") is not None

    assert not unreachable.refresh()
    assert unreachable.decide("openai", "gpt-4.1") is not None  # one failure: the recent answer still holds

    clock.now += 91
    assert unreachable.decide("openai", "gpt-4.1") is None  # older than three refreshes: fail open


def test_with_guard_on_error_closed_an_unreachable_pulse_counts_as_exceeded() -> None:
    never = guard(OSError("connection refused"), on_error="closed")
    assert never.decide("openai", "gpt-4.1") is None  # not asked yet: the app is never held up
    assert not never.refresh()

    decision = never.decide("openai", "gpt-4.1")
    assert decision is not None
    assert (decision.action, decision.reason, decision.period) == ("block", "unreachable", None)
    assert str(decision.error) == (
        "Pulse Budget Guard: Pulse could not be reached and guard_on_error is 'closed', "
        "so openai/gpt-4.1 was not called."
    )

    clock = Clock()
    seen = guard((200, state(state="ok", policy="downgrade")), (503, b""), on_error="closed", clock=clock)
    seen.refresh()
    seen.refresh()
    clock.now += 91
    downgraded = seen.decide("openai", "gpt-4.1")
    assert downgraded is not None
    assert (downgraded.action, downgraded.reason, downgraded.model) == ("downgrade", "unreachable", "gpt-4.1-mini")


def test_a_refused_key_is_reported_once(caplog: pytest.LogCaptureFixture) -> None:
    refused = guard((401, b""))

    with caplog.at_level(logging.WARNING, logger="pulse"):
        assert not refused.refresh()
        assert not refused.refresh()

    assert [record.getMessage() for record in caplog.records] == [
        "pulse: Pulse refused the API key when reading the budget guard state (HTTP 401)"
    ]


def test_the_state_is_requested_with_the_project_key() -> None:
    fetch = FakeFetch((200, state()))
    asking = Guard("https://pulse.test/v1/guard", "pk_test", fetch=fetch)

    asking.refresh()

    ((url, headers),) = fetch.requests
    assert url == "https://pulse.test/v1/guard"
    assert headers["Authorization"] == "Bearer pk_test"
    assert headers["User-Agent"].startswith("pulse-llm-python/")


# -- through a wrapped client ------------------------------------------------------------------------


@pytest.fixture
def guarded() -> Iterator[tuple[FakeTransport, FakeFetch]]:
    transport, fetch = FakeTransport(), FakeFetch((200, state()))
    client = pulse.init(
        api_key="pk_test", endpoint="https://pulse.test", transport=transport, guard_fetch=fetch, flush_interval=0.05
    )
    yield transport, fetch
    client.shutdown()
    pulse.init(enabled=False)


def answer_for(calls: list[dict[str, Any]]) -> Any:
    def answer(endpoint: str, kwargs: dict[str, Any]) -> Any:
        calls.append(kwargs)
        return load("openai_chat.json")

    return answer


def use(fetch: FakeFetch, body: bytes) -> None:
    fetch.answers = [(200, body)]
    assert pulse._client.guard is not None
    assert pulse._client.guard.refresh()


def test_a_blocked_call_never_reaches_the_provider_and_is_recorded(guarded: tuple[FakeTransport, FakeFetch]) -> None:
    transport, fetch = guarded
    use(fetch, state())
    calls: list[dict[str, Any]] = []
    client = pulse.wrap(OpenAI(answer_for(calls)))

    with pytest.raises(pulse.BudgetExceeded) as raised:
        client.chat.completions.create(model="gpt-4.1", messages=QUESTION)

    assert calls == []
    assert raised.value.period == "day"
    (span,) = sent(transport)
    assert span["status"] == "error"
    assert span["errorMessage"].startswith("BudgetExceeded: Pulse Budget Guard: the daily budget")
    assert span["model"] == "gpt-4.1"
    assert span["attributes"]["pulse.guard.action"] == "block"
    assert span["attributes"]["pulse.guard.period"] == "day"
    assert span["attributes"]["pulse.guard.reason"] == "exceeded"


def test_async_calls_are_blocked_too(guarded: tuple[FakeTransport, FakeFetch]) -> None:
    _, fetch = guarded
    use(fetch, state())
    calls: list[dict[str, Any]] = []
    client = pulse.wrap(AsyncOpenAI(answer_for(calls)))

    async def main() -> None:
        await client.chat.completions.create(model="gpt-4.1", messages=QUESTION)

    with pytest.raises(BudgetExceeded):
        run(main())
    assert calls == []


def test_a_downgraded_call_goes_to_the_cheaper_model(guarded: tuple[FakeTransport, FakeFetch]) -> None:
    transport, fetch = guarded
    use(fetch, state(policy="downgrade"))
    calls: list[dict[str, Any]] = []
    client = pulse.wrap(OpenAI(answer_for(calls)))

    response = client.chat.completions.create(model="gpt-4.1", messages=QUESTION)

    assert response.choices[0].message.content == "Your order shipped yesterday."
    assert [call["model"] for call in calls] == ["gpt-4.1-mini"]
    (span,) = sent(transport)
    assert span["name"] == "chat gpt-4.1-mini"
    assert span["attributes"]["pulse.guard.action"] == "downgrade"
    assert span["attributes"]["pulse.guard.requested_model"] == "gpt-4.1"


def test_a_warned_call_runs_and_is_marked(guarded: tuple[FakeTransport, FakeFetch]) -> None:
    transport, fetch = guarded
    use(fetch, state(policy="warn"))
    calls: list[dict[str, Any]] = []
    client = pulse.wrap(OpenAI(answer_for(calls)))

    client.chat.completions.create(model="gpt-4.1", messages=QUESTION)

    assert [call["model"] for call in calls] == ["gpt-4.1"]
    (span,) = sent(transport)
    assert span["status"] == "ok"
    assert span["attributes"]["pulse.guard.action"] == "warn"


def test_a_call_within_budget_is_untouched(guarded: tuple[FakeTransport, FakeFetch]) -> None:
    transport, fetch = guarded
    use(fetch, state(state="nearing"))
    client = pulse.wrap(OpenAI(answer_for([])))

    client.chat.completions.create(model="gpt-4.1", messages=QUESTION)

    (span,) = sent(transport)
    assert not any(key.startswith("pulse.guard.") for key in span["attributes"])


def test_the_guard_is_off_without_a_key_or_when_turned_off() -> None:
    assert pulse.init(enabled=False).guard is None
    assert pulse.init(api_key="pk_test", transport=FakeTransport(), guard=False).guard is None
    pulse.init(enabled=False)


def test_the_guard_is_configured_from_the_environment(monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setenv("PULSE_GUARD", "0")
    monkeypatch.setenv("PULSE_GUARD_ON_ERROR", "Closed")

    config = from_environment(api_key="pk_test")

    assert (config.guard, config.guard_on_error) == (False, "closed")
    assert config.guard_url == "http://localhost:8080/v1/guard"
    with pytest.raises(ValueError, match="guard_on_error"):
        from_environment(guard_on_error="sometimes")
