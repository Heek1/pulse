"""What a person thought of an answer, in the shape of the feedback API (docs/api/ingest.md)."""

from __future__ import annotations

import logging
import re
from typing import Any, Literal

from pulse import _wire

logger = logging.getLogger("pulse")

FeedbackRating = Literal["up", "down", "none"]
RATINGS: frozenset[str] = frozenset({"up", "down", "none"})

MAX_COMMENT_LENGTH = 2_000
"""Characters of a comment the API keeps."""

_TRACE_ID = re.compile(r"[0-9a-fA-F]{32}")
_NO_TRACE = "0" * 32


def make(
    trace_id: object, rating: object, comment: object, *, masking: _wire.Masking | None, capture_content: bool
) -> dict[str, Any] | None:
    """
    The request body, or ``None`` when there is nothing to send. Values often come
    straight from a web request, so a wrong one is reported, without repeating it in the
    log, and never raises. The comment is masked before it is cut, and left out when
    content capture is off.
    """
    if trace_id is None or trace_id == "":
        return None  # the answer was given outside a trace, or in one that is not recorded
    if not isinstance(trace_id, str) or _TRACE_ID.fullmatch(trace_id) is None or trace_id == _NO_TRACE:
        logger.warning("pulse: feedback needs a trace id of 32 hex characters, from current_trace_id(); not sent")
        return None
    if not isinstance(rating, str) or rating not in RATINGS:
        logger.warning("pulse: a feedback rating must be 'up', 'down' or 'none'; not sent")
        return None

    body: dict[str, Any] = {"traceId": trace_id.lower(), "rating": rating}
    if comment is None or rating == "none" or not capture_content:
        return body
    if not isinstance(comment, str):
        logger.warning("pulse: a feedback comment must be text; the rating is sent without it")
        return body
    # Half a surrogate pair, which the API's JSON reader refuses, becomes a question mark.
    well_formed = comment.strip().encode("utf-8", "replace").decode("utf-8")
    text = _wire.masked_start(well_formed, MAX_COMMENT_LENGTH, masking, {}).strip()
    if len(text) > MAX_COMMENT_LENGTH:
        text = text[: MAX_COMMENT_LENGTH - 1] + "…"
    if text:
        body["comment"] = text
    return body
