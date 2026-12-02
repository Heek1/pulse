"""
Stand-ins for the OpenAI, Anthropic and Google Gen AI clients.

They mirror the parts of each SDK's object model that ``pulse.wrap`` relies on:
the module the client class lives in, the attribute paths and keyword-only methods,
``Stream`` objects that are iterators, context managers and closeable, and async
methods that are plain functions returning a coroutine (as OpenAI's decorated
methods are). Responses come from ``tests/fixtures``. The real SDKs are not test
dependencies: they pull in MPL-2.0 packages, which the project's licence policy
excludes.
"""

from __future__ import annotations

import asyncio
import enum
import json
from collections.abc import AsyncIterator, Callable, Coroutine, Iterator
from pathlib import Path
from types import SimpleNamespace, TracebackType
from typing import Any

FIXTURES = Path(__file__).parent / "fixtures"


class FinishReason(enum.StrEnum):
    """Like ``google.genai.types.FinishReason``: a string enum."""

    STOP = "STOP"
    MAX_TOKENS = "MAX_TOKENS"


def _objects(values: dict[str, Any]) -> SimpleNamespace:
    if isinstance(values.get("finish_reason"), str) and values["finish_reason"] in FinishReason.__members__:
        values["finish_reason"] = FinishReason(values["finish_reason"])
    return SimpleNamespace(**values)


def load(name: str) -> Any:
    """A fixture as SDK-like objects with attribute access."""
    return json.loads((FIXTURES / name).read_text(encoding="utf-8"), object_hook=_objects)


def load_events(name: str) -> list[Any]:
    return [
        json.loads(line, object_hook=_objects) for line in (FIXTURES / name).read_text(encoding="utf-8").splitlines()
    ]


class Stream:
    """Like ``openai.Stream`` / ``anthropic.Stream``."""

    def __init__(self, items: list[Any], *, fail_after: int | None = None) -> None:
        self._items = items
        self._iterator = self.__stream__()
        self._fail_after = fail_after
        self.closed = False
        self.response = SimpleNamespace(status_code=200)

    def __stream__(self) -> Iterator[Any]:
        for number, item in enumerate(self._items):
            if self._fail_after is not None and number == self._fail_after:
                raise ConnectionError("stream interrupted")
            yield item

    def __next__(self) -> Any:
        return self._iterator.__next__()

    def __iter__(self) -> Iterator[Any]:
        yield from self._iterator

    def __enter__(self) -> Stream:
        return self

    def __exit__(self, kind: type[BaseException] | None, error: BaseException | None, tb: TracebackType | None) -> None:
        self.close()

    def close(self) -> None:
        self.closed = True


class AsyncStream:
    """Like ``openai.AsyncStream`` / ``anthropic.AsyncStream``."""

    def __init__(self, items: list[Any]) -> None:
        self._items = iter(items)
        self.closed = False

    def __aiter__(self) -> AsyncStream:
        return self

    async def __anext__(self) -> Any:
        try:
            return next(self._items)
        except StopIteration:
            raise StopAsyncIteration from None

    async def __aenter__(self) -> AsyncStream:
        return self

    async def __aexit__(
        self, kind: type[BaseException] | None, error: BaseException | None, tb: TracebackType | None
    ) -> None:
        await self.close()

    async def close(self) -> None:
        self.closed = True


Reply = Callable[[str, dict[str, Any]], Any]


class _Method:
    """``create`` and friends: keyword-only, records each request, answers from ``reply``."""

    def __init__(self, client: Any, endpoint: str, *, is_async: bool) -> None:
        self._client = client
        self._endpoint = endpoint
        self._is_async = is_async

    def __call__(self, **kwargs: Any) -> Any:
        self._client.requests.append((self._endpoint, kwargs))
        if not self._is_async:
            return self._client.reply(self._endpoint, kwargs)

        async def respond() -> Any:  # a plain function returning a coroutine, like OpenAI's decorated methods
            return self._client.reply(self._endpoint, kwargs)

        return respond()


def _resource(**methods: Any) -> SimpleNamespace:
    return SimpleNamespace(**methods)


class _Client:
    def __init__(self, reply: Reply, *, timeout: float = 60.0) -> None:
        self.reply = reply
        self.timeout = timeout
        self.requests: list[tuple[str, dict[str, Any]]] = []
        self.closed = False

    def with_options(self, *, timeout: float) -> Any:
        clone = type(self)(self.reply, timeout=timeout)
        clone.requests = self.requests
        return clone

    def __enter__(self) -> Any:
        return self

    def __exit__(self, kind: type[BaseException] | None, error: BaseException | None, tb: TracebackType | None) -> None:
        self.closed = True


class OpenAI(_Client):
    __module__ = "openai._client"
    is_async = False

    def __init__(self, reply: Reply, *, timeout: float = 60.0) -> None:
        super().__init__(reply, timeout=timeout)
        method = self._method
        self.chat = _resource(completions=_resource(create=method("chat.completions")))
        self.responses = _resource(create=method("responses"))
        self.embeddings = _resource(create=method("embeddings"))
        self.models = _resource(list=lambda: ["gpt-4.1-mini"])

    def _method(self, endpoint: str) -> _Method:
        return _Method(self, endpoint, is_async=self.is_async)


class AsyncOpenAI(OpenAI):
    __module__ = "openai._client"
    is_async = True


class Anthropic(_Client):
    __module__ = "anthropic._client"
    is_async = False

    def __init__(self, reply: Reply, *, timeout: float = 60.0) -> None:
        super().__init__(reply, timeout=timeout)
        self.messages = _resource(
            create=_Method(self, "messages", is_async=self.is_async),
            count_tokens=lambda **_: SimpleNamespace(input_tokens=10),
        )


class AsyncAnthropic(Anthropic):
    __module__ = "anthropic._client"
    is_async = True


class Groq(OpenAI):
    """An OpenAI-compatible SDK from another vendor."""

    __module__ = "groq._client"


class Gemini:
    """Like ``google.genai.Client``: sync methods under ``models``, async ones under ``aio.models``."""

    __module__ = "google.genai.client"

    def __init__(self, reply: Reply) -> None:
        self.reply = reply
        self.requests: list[tuple[str, dict[str, Any]]] = []
        self.models = _GeminiModels(self)
        self.aio = SimpleNamespace(models=_AsyncGeminiModels(self))


class _GeminiModels:
    def __init__(self, client: Gemini) -> None:
        self._client = client

    def generate_content(self, *, model: str, contents: Any, config: Any = None) -> Any:
        return self._client.reply("generate_content", {"model": model, "contents": contents, "config": config})

    def generate_content_stream(self, *, model: str, contents: Any, config: Any = None) -> Iterator[Any]:
        yield from self._client.reply("generate_content_stream", {"model": model, "contents": contents})


class _AsyncGeminiModels:
    def __init__(self, client: Gemini) -> None:
        self._client = client

    async def generate_content(self, *, model: str, contents: Any, config: Any = None) -> Any:
        return self._client.reply("generate_content", {"model": model, "contents": contents, "config": config})

    async def generate_content_stream(self, *, model: str, contents: Any, config: Any = None) -> AsyncIterator[Any]:
        items = self._client.reply("generate_content_stream", {"model": model, "contents": contents})

        async def chunks() -> AsyncIterator[Any]:
            for item in items:
                yield item

        return chunks()


def run(coroutine: Coroutine[Any, Any, Any]) -> Any:
    return asyncio.run(coroutine)
