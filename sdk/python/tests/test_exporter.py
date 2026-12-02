from __future__ import annotations

import threading
import time
from collections.abc import Mapping
from typing import Any

from pulse._config import Config
from pulse._exporter import BatchExporter

from .conftest import FakeTransport


def make(transport: Any, **settings: Any) -> BatchExporter:
    config = Config(api_key="pk_test", endpoint="https://pulse.test", flush_interval=0.05, **settings)
    return BatchExporter(config, transport, random_fraction=lambda: 0.0)


def span(number: int) -> dict[str, Any]:
    return {"spanId": f"{number:016x}"}


def test_batches_respect_the_size_limit() -> None:
    fake = FakeTransport()
    exporter = make(fake, max_batch_spans=2)
    for i in range(5):
        exporter.enqueue(span(i))

    assert exporter.flush(timeout=5)
    assert [len(body["spans"]) for _, body, _ in fake.requests] in ([2, 2, 1], [1, 2, 2], [2, 1, 2])
    assert len(fake.spans) == 5
    exporter.shutdown()


def test_retry_after_is_honoured_on_429() -> None:
    fake = FakeTransport([(429, {"Retry-After": "0"}), (202, {})])
    exporter = make(fake)
    exporter.enqueue(span(1))

    assert exporter.flush(timeout=5)
    assert len(fake.requests) == 2
    assert exporter.dropped == 0
    exporter.shutdown()


def test_client_errors_are_not_retried() -> None:
    fake = FakeTransport([(401, {})])
    exporter = make(fake)
    exporter.enqueue(span(1))

    assert exporter.flush(timeout=5)
    assert len(fake.requests) == 1
    exporter.shutdown()


def test_network_errors_are_retried_with_backoff_then_dropped() -> None:
    fake = FakeTransport([OSError("unreachable")] * 3)
    exporter = make(fake, max_retries=2)
    exporter.enqueue(span(1))

    assert exporter.flush(timeout=10)
    assert len(fake.requests) == 3
    assert exporter.dropped == 1
    exporter.shutdown()


def test_a_full_queue_drops_the_oldest_spans() -> None:
    release = threading.Event()

    def blocking(url: str, body: bytes, headers: Mapping[str, str], timeout: float) -> tuple[int, Mapping[str, str]]:
        release.wait(5)
        return 202, {}

    exporter = make(blocking, max_batch_spans=1, max_queue_spans=3)
    exporter.enqueue(span(0))
    deadline = time.monotonic() + 5
    while exporter._in_flight == 0 and time.monotonic() < deadline:
        time.sleep(0.01)

    for i in range(1, 6):
        exporter.enqueue(span(i))

    assert exporter.dropped == 2
    release.set()
    assert exporter.flush(timeout=5)
    exporter.shutdown()


def test_unexpected_transport_errors_never_escape() -> None:
    fake = FakeTransport([RuntimeError("bug in a custom transport")])
    exporter = make(fake)
    exporter.enqueue(span(1))

    assert exporter.flush(timeout=5)
    exporter.shutdown()


def test_shutdown_is_idempotent_and_ignores_later_spans() -> None:
    fake = FakeTransport()
    exporter = make(fake)
    exporter.enqueue(span(1))

    exporter.shutdown()
    exporter.shutdown()
    exporter.enqueue(span(2))

    assert len(fake.spans) == 1
