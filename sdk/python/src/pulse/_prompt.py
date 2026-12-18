"""
Prompt blocks: model calls made inside one say which prompt, and which version of
it, they ran with (docs/decisions/0048). The block lives in the same context as the
current span, so it follows ``await`` and threads started with a copied context.
"""

from __future__ import annotations

import functools
import inspect
import logging
from collections.abc import Awaitable, Callable
from contextvars import ContextVar, Token
from dataclasses import dataclass
from types import TracebackType
from typing import Any, ParamSpec, TypeVar, cast

logger = logging.getLogger("pulse")

P = ParamSpec("P")
R = TypeVar("R")

NAME_ATTRIBUTE = "gen_ai.prompt.name"
VERSION_ATTRIBUTE = "gen_ai.prompt.version"
MAX_NAME_LENGTH = 128
MAX_VERSION_LENGTH = 64


@dataclass(frozen=True, slots=True)
class PromptRef:
    """A prompt's name and, when given, its version."""

    name: str
    version: str | None = None


_current: ContextVar[PromptRef | None] = ContextVar("pulse_current_prompt", default=None)


def current_prompt() -> PromptRef | None:
    """The prompt of the innermost prompt block in the current context, if any."""
    return _current.get()


def _label(value: object, limit: int) -> str | None:
    if not isinstance(value, str):
        return None
    text = value.strip()
    if not 0 < len(text) <= limit or any(ord(c) < 0x20 or 0x7F <= ord(c) <= 0x9F for c in text):
        return None
    return text


def _version(value: object) -> str | None:
    # A whole number is a version too, sent as its digits; True is not a number here.
    if isinstance(value, int) and not isinstance(value, bool):
        return str(value) if value >= 0 else None
    return _label(value, MAX_VERSION_LENGTH)


def make(name: object, version: object = None) -> PromptRef | None:
    """
    The prompt a block records, or ``None`` when the name is unusable. A version
    that is not a short label or a whole number is left out. Neither raises: a
    bad label must not break the application, and the server ignores it anyway.
    """
    label = _label(name, MAX_NAME_LENGTH)
    if label is None:
        logger.warning(
            "pulse: a prompt name must be text of 1 to %d characters without control characters; "
            "calls in this block record no prompt",
            MAX_NAME_LENGTH,
        )
        return None
    if version is None:
        return PromptRef(label)
    kept = _version(version)
    if kept is None:
        logger.warning(
            "pulse: a prompt version must be text of 1 to %d characters or a whole number; prompt %r records none",
            MAX_VERSION_LENGTH,
            label,
        )
    return PromptRef(label, kept)


class PromptScope:
    """``with``/``async with`` block or decorator that marks the model calls inside it with a prompt."""

    def __init__(self, prompt: PromptRef | None) -> None:
        self.prompt = prompt
        self._token: Token[PromptRef | None] | None = None

    def __enter__(self) -> PromptRef | None:
        return self._open()

    def __exit__(self, kind: type[BaseException] | None, error: BaseException | None, tb: TracebackType | None) -> None:
        self._close()

    async def __aenter__(self) -> PromptRef | None:
        return self._open()

    async def __aexit__(
        self, kind: type[BaseException] | None, error: BaseException | None, tb: TracebackType | None
    ) -> None:
        self._close()

    def __call__(self, function: Callable[P, R]) -> Callable[P, R]:
        prompt = self.prompt

        if inspect.iscoroutinefunction(function):
            async_function = cast("Callable[P, Awaitable[Any]]", function)

            @functools.wraps(function)
            async def async_wrapper(*args: P.args, **kwargs: P.kwargs) -> Any:
                # A fresh scope per call: the decorated function may run concurrently.
                async with PromptScope(prompt):
                    return await async_function(*args, **kwargs)

            return cast("Callable[P, R]", async_wrapper)

        @functools.wraps(function)
        def wrapper(*args: P.args, **kwargs: P.kwargs) -> R:
            with PromptScope(prompt):
                return function(*args, **kwargs)

        return wrapper

    def _open(self) -> PromptRef | None:
        # A block whose name was unusable leaves the enclosing block's prompt in place.
        if self.prompt is not None:
            self._token = _current.set(self.prompt)
        return current_prompt()

    def _close(self) -> None:
        if self._token is not None:
            _current.reset(self._token)
            self._token = None
