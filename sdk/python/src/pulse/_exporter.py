"""Background batching sender. It never blocks the application and never raises into it."""

from __future__ import annotations

import gzip
import json
import logging
import random
import threading
import urllib.error
import urllib.request
from collections import deque
from collections.abc import Callable, Mapping
from typing import Any, Protocol

from pulse._config import Config
from pulse._version import __version__
from pulse._wire import MAX_BODY_BYTES

logger = logging.getLogger("pulse")

_RETRYABLE = frozenset({408, 425, 429, 500, 502, 503, 504})
_MAX_DELAY = 60.0


class Transport(Protocol):
    """Sends one request and returns the status code and headers."""

    def __call__(
        self, url: str, body: bytes, headers: Mapping[str, str], timeout: float
    ) -> tuple[int, Mapping[str, str]]: ...


def urllib_transport(
    url: str, body: bytes, headers: Mapping[str, str], timeout: float
) -> tuple[int, Mapping[str, str]]:
    """The default transport: the standard library, no dependencies."""
    request = urllib.request.Request(url, data=body, headers=dict(headers), method="POST")  # noqa: S310 - scheme validated in Config
    try:
        with urllib.request.urlopen(request, timeout=timeout) as response:  # noqa: S310
            return response.status, dict(response.headers)
    except urllib.error.HTTPError as error:
        return error.code, dict(error.headers or {})


class BatchExporter:
    """
    Queues finished spans and sends them from a daemon thread every
    ``flush_interval`` seconds or ``max_batch_spans`` spans, whichever comes first.

    * Bodies are gzip-compressed JSON in the ingest contract's shape.
    * ``429``/``503``/``5xx`` and network errors are retried with jittered
      exponential backoff, honouring ``Retry-After``; client errors (bad key,
      invalid batch) are logged and dropped, because retrying cannot fix them.
    * When the queue is full the oldest spans are dropped and counted: memory
      stays bounded even when Pulse is unreachable for a long time.
    """

    def __init__(
        self,
        config: Config,
        transport: Transport = urllib_transport,
        random_fraction: Callable[[], float] = random.random,
    ) -> None:
        self._config = config
        self._transport = transport
        self._random = random_fraction
        self._queue: deque[dict[str, Any]] = deque()
        self._lock = threading.Condition()
        self._stopping = threading.Event()
        self._in_flight = 0
        self._thread: threading.Thread | None = None
        self.dropped = 0
        self.sent = 0

    def enqueue(self, span: dict[str, Any]) -> None:
        """Adds a finished span; returns immediately."""
        with self._lock:
            if self._stopping.is_set():
                return
            if len(self._queue) >= self._config.max_queue_spans:
                self._queue.popleft()
                self.dropped += 1
            self._queue.append(span)
            self._ensure_thread()
            if len(self._queue) >= self._config.max_batch_spans:
                self._lock.notify_all()

    def flush(self, timeout: float | None = None) -> bool:
        """Sends everything queued so far. Returns ``False`` if ``timeout`` expired first."""
        with self._lock:
            if not self._queue and self._in_flight == 0:
                return True
            self._ensure_thread()
            self._flush_requested = True
            self._lock.notify_all()
            return self._lock.wait_for(lambda: not self._queue and self._in_flight == 0, timeout)

    def shutdown(self, timeout: float | None = None) -> None:
        """Flushes, then stops the sender thread. Safe to call more than once."""
        if self._stopping.is_set():
            return
        self.flush(self._config.shutdown_timeout if timeout is None else timeout)
        self._stopping.set()
        with self._lock:
            self._lock.notify_all()
        if self._thread is not None:
            self._thread.join(timeout=1.0)

    # -- sender thread ---------------------------------------------------------------------------

    _flush_requested = False

    def _ensure_thread(self) -> None:
        if self._thread is None or not self._thread.is_alive():
            self._thread = threading.Thread(target=self._run, name="pulse-exporter", daemon=True)
            self._thread.start()

    def _run(self) -> None:
        while not self._stopping.is_set():
            with self._lock:
                self._lock.wait_for(
                    lambda: (
                        self._stopping.is_set()
                        or self._flush_requested
                        or len(self._queue) >= self._config.max_batch_spans
                    ),
                    timeout=self._config.flush_interval,
                )
                self._flush_requested = False
                batch = [self._queue.popleft() for _ in range(min(len(self._queue), self._config.max_batch_spans))]
                self._in_flight = len(batch)
            while batch:
                self._send_safely(batch)
                with self._lock:
                    self.sent += len(batch)
                    batch = [self._queue.popleft() for _ in range(min(len(self._queue), self._config.max_batch_spans))]
                    self._in_flight = len(batch)
                    self._lock.notify_all()

    def _send_safely(self, batch: list[dict[str, Any]]) -> None:
        try:
            self._send(batch)
        except Exception:
            logger.exception("pulse: dropped %d spans after an unexpected error", len(batch))

    def _send(self, batch: list[dict[str, Any]]) -> None:
        raw = json.dumps({"spans": batch}, separators=(",", ":"), default=str).encode()
        if len(raw) > MAX_BODY_BYTES and len(batch) > 1:
            # The API refuses bodies over 1 MiB without retry; halves are sent separately.
            middle = len(batch) // 2
            self._send(batch[:middle])
            self._send(batch[middle:])
            return
        body = gzip.compress(raw)
        headers = {
            "Content-Type": "application/json",
            "Content-Encoding": "gzip",
            "User-Agent": f"pulse-sdk-python/{__version__}",
        }
        if self._config.api_key:
            headers["Authorization"] = f"Bearer {self._config.api_key}"

        for attempt in range(self._config.max_retries + 1):
            delay: float | None
            try:
                status, response_headers = self._transport(
                    self._config.spans_url, body, headers, self._config.request_timeout
                )
            except OSError as error:
                status, delay = 0, None
                logger.debug("pulse: send failed (%s), attempt %d", error, attempt + 1)
            else:
                if 200 <= status < 300:
                    return
                if status not in _RETRYABLE:
                    logger.warning("pulse: Pulse rejected %d spans with HTTP %d; not retrying", len(batch), status)
                    return
                delay = _retry_after(response_headers)

            if attempt == self._config.max_retries or self._stopping.is_set():
                break
            wait = delay if delay is not None else self._backoff(attempt)
            if self._stopping.wait(min(wait, _MAX_DELAY)):
                break

        self.dropped += len(batch)
        logger.warning("pulse: dropped %d spans after %d attempts", len(batch), self._config.max_retries + 1)

    def _backoff(self, attempt: int) -> float:
        base: float = min(30.0, 0.5 * 2**attempt)
        return base * (0.5 + self._random() / 2)


def _retry_after(headers: Mapping[str, str]) -> float | None:
    for key, value in headers.items():
        if key.lower() == "retry-after":
            try:
                return max(0.0, float(value))
            except ValueError:
                return None
    return None
