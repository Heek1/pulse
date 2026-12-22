"""Configuration, from arguments or ``PULSE_*`` environment variables."""

from __future__ import annotations

import os
from dataclasses import dataclass

from pulse._privacy import PrivacyShield

DEFAULT_ENDPOINT = "http://localhost:8080"

# What a terminal wraps pasted text in when bracketed paste is on: invisible on
# screen, but no HTTP server accepts a header that contains them.
_PASTE_MARKERS = ("\x1b[200~", "\x1b[201~")


def clean_api_key(value: str | None) -> str | None:
    """
    Removes what copying and pasting leaves around a key: surrounding whitespace and
    line breaks, a byte order mark, and a terminal's bracketed-paste markers. Returns
    ``None`` when nothing is left.
    """
    if value is None:
        return None
    for marker in _PASTE_MARKERS:
        value = value.replace(marker, "")
    return value.strip().strip("﻿").strip() or None


def is_sendable_api_key(value: str) -> bool:
    """True if the key fits in an HTTP header: printable ASCII, without spaces."""
    return all("!" <= character <= "~" for character in value)


@dataclass(frozen=True, slots=True)
class Config:
    """Settings of one Pulse client. Every field has a safe default."""

    api_key: str | None = None
    endpoint: str = DEFAULT_ENDPOINT
    enabled: bool = True
    sample_rate: float = 1.0
    capture_content: bool = True
    privacy: bool | PrivacyShield = True
    privacy_key: str | None = None
    flush_interval: float = 2.0
    max_batch_spans: int = 100
    max_queue_spans: int = 10_000
    max_retries: int = 5
    request_timeout: float = 10.0
    shutdown_timeout: float = 5.0
    guard: bool = True
    guard_on_error: str = "open"

    def __post_init__(self) -> None:
        object.__setattr__(self, "api_key", clean_api_key(self.api_key))
        if not self.endpoint.startswith(("https://", "http://")):
            raise ValueError("endpoint must be an http:// or https:// URL")
        if not 0.0 <= self.sample_rate <= 1.0:
            raise ValueError("sample_rate must be between 0 and 1")
        if self.flush_interval <= 0 or self.request_timeout <= 0 or self.shutdown_timeout < 0:
            raise ValueError("intervals and timeouts must be positive")
        if not 1 <= self.max_batch_spans <= 500:
            raise ValueError("max_batch_spans must be between 1 and 500 (the ingest limit)")
        if self.max_queue_spans < self.max_batch_spans:
            raise ValueError("max_queue_spans must be at least max_batch_spans")
        if self.max_retries < 0:
            raise ValueError("max_retries must not be negative")
        if self.guard_on_error not in ("open", "closed"):
            raise ValueError("guard_on_error must be 'open' or 'closed'")

    @property
    def spans_url(self) -> str:
        """Full URL of the ingest endpoint."""
        return self.endpoint.rstrip("/") + "/v1/spans"

    @property
    def feedback_url(self) -> str:
        """Full URL of the user feedback endpoint."""
        return self.endpoint.rstrip("/") + "/v1/feedback"

    @property
    def guard_url(self) -> str:
        """Full URL of the Budget Guard state."""
        return self.endpoint.rstrip("/") + "/v1/guard"


def _env_bool(name: str) -> bool | None:
    value = os.environ.get(name)
    if value is None:
        return None
    return value.strip().lower() in {"1", "true", "yes", "on"}


def _env_float(name: str) -> float | None:
    value = os.environ.get(name)
    return float(value) if value is not None and value.strip() else None


def from_environment(**overrides: object) -> Config:
    """Builds a config: explicit arguments win over ``PULSE_*`` variables, which win over defaults."""
    values: dict[str, object] = {}
    if (api_key := os.environ.get("PULSE_API_KEY")) is not None:
        values["api_key"] = api_key
    if (endpoint := os.environ.get("PULSE_ENDPOINT")) is not None:
        values["endpoint"] = endpoint
    if (enabled := _env_bool("PULSE_ENABLED")) is not None:
        values["enabled"] = enabled
    if (capture := _env_bool("PULSE_CAPTURE_CONTENT")) is not None:
        values["capture_content"] = capture
    if (rate := _env_float("PULSE_SAMPLE_RATE")) is not None:
        values["sample_rate"] = rate
    if (privacy := _env_bool("PULSE_PRIVACY")) is not None:
        values["privacy"] = privacy
    if privacy_key := os.environ.get("PULSE_PRIVACY_KEY"):
        values["privacy_key"] = privacy_key
    if (guard := _env_bool("PULSE_GUARD")) is not None:
        values["guard"] = guard
    if guard_on_error := os.environ.get("PULSE_GUARD_ON_ERROR", "").strip().lower():
        values["guard_on_error"] = guard_on_error
    values.update({key: value for key, value in overrides.items() if value is not None})
    return Config(**values)  # type: ignore[arg-type]
