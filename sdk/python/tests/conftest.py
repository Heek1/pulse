from __future__ import annotations

import gzip
import json
from collections.abc import Iterator, Mapping
from typing import Any

import pytest

import pulse


class FakeTransport:
    """Records requests instead of sending them; replies from a script, then with 202."""

    def __init__(self, responses: list[tuple[int, dict[str, str]] | Exception] | None = None) -> None:
        self.responses = list(responses or [])
        self.requests: list[tuple[str, dict[str, Any], dict[str, str]]] = []

    def __call__(
        self, url: str, body: bytes, headers: Mapping[str, str], timeout: float
    ) -> tuple[int, Mapping[str, str]]:
        self.requests.append((url, json.loads(gzip.decompress(body)), dict(headers)))
        if self.responses:
            response = self.responses.pop(0)
            if isinstance(response, Exception):
                raise response
            return response
        return 202, {}

    @property
    def spans(self) -> list[dict[str, Any]]:
        return [span for _, body, _ in self.requests for span in body.get("spans", [])]

    @property
    def feedback(self) -> list[dict[str, Any]]:
        return [body for url, body, _ in self.requests if url.endswith("/v1/feedback")]


INACTIVE_GUARD = b'{"active":false,"state":"ok","downgrades":[],"refreshSeconds":30}'


@pytest.fixture(autouse=True)
def _no_guard_requests(monkeypatch: pytest.MonkeyPatch) -> None:
    """Budget Guard fetches from a background thread: in tests it never reaches the network."""
    monkeypatch.setattr("pulse._guard.urllib_fetch", lambda url, headers, timeout: (200, INACTIVE_GUARD))


@pytest.fixture
def transport() -> Iterator[FakeTransport]:
    fake = FakeTransport()
    pulse.init(api_key="pk_test", endpoint="https://pulse.test", transport=fake, flush_interval=0.05)
    yield fake
    pulse.init(enabled=False)


def sent(transport: FakeTransport) -> list[dict[str, Any]]:
    """Flushes and returns everything sent so far."""
    assert pulse.flush(timeout=5)
    return transport.spans
