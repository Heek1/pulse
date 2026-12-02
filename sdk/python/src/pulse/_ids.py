"""W3C trace-context identifiers."""

from __future__ import annotations

import secrets


def new_trace_id() -> str:
    """A random 16-byte trace id as 32 lowercase hex characters (never all zeros)."""
    while True:
        value = secrets.token_hex(16)
        if value != "0" * 32:
            return value


def new_span_id() -> str:
    """A random 8-byte span id as 16 lowercase hex characters (never all zeros)."""
    while True:
        value = secrets.token_hex(8)
        if value != "0" * 16:
            return value
