"""
Keeping spans inside the ingest contract (docs/api/ingest.md).

The API rejects a whole batch when one span breaks a rule, so the SDK enforces the
rules itself: one oddly named span or one deeply nested prompt must never cost the
other spans in its batch.
"""

from __future__ import annotations

import dataclasses
import json
import logging
import math
import re
from collections.abc import Iterable, Mapping, MutableMapping
from datetime import date, datetime, time
from enum import Enum
from typing import Any, Protocol

logger = logging.getLogger("pulse")

MAX_CONTENT_BYTES = 32 * 1024
"""``input`` and ``output`` above this size are replaced by a truncation marker, as the API would."""

MAX_BODY_BYTES = 1_000_000
"""A request body stays below the API's 1 MiB limit (before and after gzip)."""

_MAX_DEPTH = 20  # the API allows 32 levels for the whole body; a span's content starts at level 4
_PREVIEW_CHARS = 1024
_LONGEST_MASKED_VALUE = 9 * 1024  # a PEM private key block, the longest value Privacy Shield detects
_MAX_ATTRIBUTES = 64
_MAX_ATTRIBUTE_BYTES = 16 * 1024
_MAX_ATTRIBUTE_TEXT = 1024
_MAX_METADATA = 64
_MAX_METADATA_BYTES = 8 * 1024
_MAX_TAGS = 20
_MAX_TAG_LENGTH = 64
_MAX_TOKENS = 10_000_000

_CONTROL = re.compile(r"[\x00-\x1f\x7f-\x9f]")
_NOT_TOKEN = re.compile(r"[^\x21-\x7e]")


def to_json(value: Any, depth: int = 0) -> Any:  # noqa: PLR0911 - one return per supported type
    """
    A JSON-safe deep copy of ``value``. Copying at capture time means later changes to
    the caller's objects (a chat history that keeps growing) never leak into the span.
    Iterators are never consumed; anything unknown becomes its ``str``.
    """
    if value is None or isinstance(value, bool | int | str):
        return value
    if isinstance(value, float):
        return value if math.isfinite(value) else str(value)
    if depth >= _MAX_DEPTH:
        return "…"
    if isinstance(value, Enum):
        return to_json(value.value, depth + 1)
    if isinstance(value, Mapping):
        return {str(key): to_json(item, depth + 1) for key, item in value.items()}
    if isinstance(value, list | tuple | set | frozenset):
        return [to_json(item, depth + 1) for item in value]
    if isinstance(value, bytes | bytearray | memoryview):
        return f"<{len(value)} bytes>"
    if isinstance(value, datetime | date | time):
        return value.isoformat()
    dump = getattr(value, "model_dump", None)  # pydantic models: OpenAI, Anthropic and Gemini types
    if callable(dump):
        try:
            return to_json(dump(exclude_none=True), depth + 1)
        except Exception:  # noqa: BLE001 - fall back to the generic paths below
            logger.debug("pulse: model_dump failed for %s", type(value).__name__)
    if dataclasses.is_dataclass(value) and not isinstance(value, type):
        return {field.name: to_json(getattr(value, field.name), depth + 1) for field in dataclasses.fields(value)}
    fields = getattr(value, "__dict__", None)
    if isinstance(fields, dict):
        return {str(key): to_json(item, depth + 1) for key, item in fields.items() if not str(key).startswith("_")}
    return str(value)


class Masking(Protocol):
    """Privacy Shield, as content capture sees it."""

    def mask(self, text: str, counts: MutableMapping[str, Any]) -> str: ...

    def mask_tree(self, value: Any, counts: MutableMapping[str, Any]) -> Any: ...


def content(value: Any, masking: Masking | None = None, counts: MutableMapping[str, Any] | None = None) -> Any:
    """
    Captured ``input``/``output``: a JSON-safe copy, masked by Privacy Shield (masked
    values are counted into ``counts``), and replaced by a marker with a masked preview
    when larger than 32 KiB.
    """
    try:
        copy = to_json(value)
        encoded = json.dumps(copy, separators=(",", ":"), ensure_ascii=False)
    except Exception:
        logger.debug("pulse: could not capture content of type %s", type(value).__name__, exc_info=True)
        return None
    size = len(encoded.encode())
    tally = counts if counts is not None else {}
    if size <= MAX_CONTENT_BYTES:
        return masking.mask_tree(copy, tally) if masking is not None else copy
    preview = masked_start(encoded, _PREVIEW_CHARS, masking, tally)[:_PREVIEW_CHARS]
    return {"pulseTruncated": True, "originalBytes": size, "preview": preview}


def masked_start(value: str, length: int, masking: Masking | None, counts: MutableMapping[str, Any]) -> str:
    """
    The start of ``value``, masked: at least its first ``length`` characters, or all of it.
    Only as much is masked as that needs, however long ``value`` is. A value cut off at the
    end of the masked window is not detected, so the window grows until that unmasked tail
    lies beyond ``length``, even after masking has shortened the text in front of it.
    """
    if masking is None:
        return value
    window = 16 * 1024
    while True:
        scratch: dict[str, Any] = {}
        masked = masking.mask(value[:window], scratch)
        if window >= len(value) or len(masked) - _LONGEST_MASKED_VALUE >= length:
            for key, count in scratch.items():
                counts[key] = counts.get(key, 0) + count
            return masked
        window *= 2


def text(value: Any, max_length: int) -> str | None:
    """A free-text field without control characters, cut to ``max_length``; ``None`` when empty."""
    if value is None:
        return None
    cleaned = _CONTROL.sub(" ", str(value)).strip()[:max_length]
    return cleaned or None


def token(value: Any, max_length: int) -> str | None:
    """An identifier made of printable ASCII without spaces (provider, model); ``None`` when empty."""
    if value is None:
        return None
    cleaned = _NOT_TOKEN.sub("-", str(value).strip())[:max_length].strip("-")
    return cleaned or None


def token_count(value: Any) -> int | None:
    """A token count the API accepts, or ``None``."""
    if isinstance(value, bool) or not isinstance(value, int) or value < 0:
        return None
    return min(value, _MAX_TOKENS)


def attributes(values: Mapping[str, Any]) -> dict[str, Any] | None:
    """At most 64 scalar attributes within 16 KiB; later ones are dropped first."""
    kept: dict[str, Any] = {}
    size = 2
    for key, raw in values.items():
        if len(kept) == _MAX_ATTRIBUTES:
            break
        name = text(key, 128)
        if name is None:
            continue
        value = _scalar(raw)
        entry = len(json.dumps({name: value}, ensure_ascii=False).encode())
        if size + entry > _MAX_ATTRIBUTE_BYTES:
            continue
        kept[name] = value
        size += entry
    return kept or None


def metadata(values: Mapping[str, Any]) -> dict[str, Any] | None:
    """Trace metadata: at most 64 JSON-safe properties within 8 KiB; later ones are dropped first."""
    kept: dict[str, Any] = {}
    size = 2
    for key, raw in values.items():
        if len(kept) == _MAX_METADATA:
            break
        value = to_json(raw, depth=4)
        entry = len(json.dumps({str(key): value}, ensure_ascii=False).encode())
        if size + entry > _MAX_METADATA_BYTES:
            continue
        kept[str(key)] = value
        size += entry
    return kept or None


def tags(values: Iterable[Any]) -> list[str] | None:
    """At most 20 distinct tags of 1-64 characters."""
    kept: list[str] = []
    for value in values:
        tag = text(value, _MAX_TAG_LENGTH)
        if tag is not None and tag not in kept:
            kept.append(tag)
            if len(kept) == _MAX_TAGS:
                break
    return kept or None


def _scalar(value: Any) -> str | int | float | bool | None:
    if value is None or isinstance(value, bool | int):
        return value
    if isinstance(value, float):
        return value if math.isfinite(value) else str(value)
    as_text = value if isinstance(value, str) else str(value)
    return as_text[:_MAX_ATTRIBUTE_TEXT]
