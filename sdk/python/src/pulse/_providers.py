"""
What to record from each provider's requests and responses.

Responses are read by attribute (or key) name only, so these adapters work with the
SDKs' pydantic objects, with plain dictionaries, and across SDK versions that add
fields. Anything missing is simply not recorded. Outputs use one provider-neutral
shape so the dashboard and Replay can compare models side by side:

    {"role": "assistant", "content": "...", "tool_calls": [{"id": ..., "name": ..., "arguments": ...}]}
"""

from __future__ import annotations

import json
from collections.abc import Iterable, Mapping
from typing import Any

from pulse._span import Span
from pulse._wrap import Accumulator, Operation, Shape

# Request parameters recorded as OpenTelemetry GenAI attributes.
_OPENAI_PARAMETERS = {
    "temperature": "gen_ai.request.temperature",
    "top_p": "gen_ai.request.top_p",
    "max_tokens": "gen_ai.request.max_tokens",
    "max_completion_tokens": "gen_ai.request.max_tokens",
    "max_output_tokens": "gen_ai.request.max_tokens",
    "presence_penalty": "gen_ai.request.presence_penalty",
    "frequency_penalty": "gen_ai.request.frequency_penalty",
    "seed": "gen_ai.request.seed",
}
_ANTHROPIC_PARAMETERS = {
    "temperature": "gen_ai.request.temperature",
    "top_p": "gen_ai.request.top_p",
    "top_k": "gen_ai.request.top_k",
    "max_tokens": "gen_ai.request.max_tokens",
}
_GEMINI_PARAMETERS = {
    "temperature": "gen_ai.request.temperature",
    "top_p": "gen_ai.request.top_p",
    "top_k": "gen_ai.request.top_k",
    "max_output_tokens": "gen_ai.request.max_tokens",
    "seed": "gen_ai.request.seed",
}


# -- helpers -------------------------------------------------------------------------------------


def get(value: Any, *path: str) -> Any:
    """Follows ``path`` through attributes or keys; ``None`` as soon as a step is missing."""
    for name in path:
        if value is None:
            return None
        value = value.get(name) if isinstance(value, Mapping) else getattr(value, name, None)
    return value


def _items(value: Any) -> list[Any]:
    return list(value) if isinstance(value, Iterable) and not isinstance(value, str | bytes | Mapping) else []


def _int(value: Any) -> int | None:
    return value if isinstance(value, int) and not isinstance(value, bool) else None


def _name(value: Any) -> str | None:
    """Enum members (Gemini's finish reasons) become their value; strings stay as they are."""
    value = getattr(value, "value", value)
    return str(value) if value is not None else None


def _set(span: Span, key: str, value: Any) -> None:
    if isinstance(value, bool | int | float | str):
        span.set_attribute(key, value)


CACHE_READ = "gen_ai.usage.cache_read.input_tokens"
CACHE_WRITE = "gen_ai.usage.cache_creation.input_tokens"
CACHE_WRITE_LONG = "pulse.usage.cache_creation.long_input_tokens"


def _cache(span: Span, *, read: Any, written: Any = None, written_long: Any = None) -> None:
    """Prompt-cache counts, each a part of the span's input tokens; Pulse prices them at the cache rates."""
    _set(span, CACHE_READ, _int(read))
    _set(span, CACHE_WRITE, _int(written))
    _set(span, CACHE_WRITE_LONG, _int(written_long))


def _parameters(span: Span, source: Any, names: Mapping[str, str]) -> None:
    for key, attribute in names.items():
        _set(span, attribute, get(source, key))


def _model(span: Span, value: Any) -> None:
    if isinstance(value, str) and value:
        span.model = value


def _drop_none(values: Mapping[str, Any]) -> dict[str, Any]:
    return {key: value for key, value in values.items() if value is not None}


def _message(content: str | None, tool_calls: list[dict[str, Any]]) -> dict[str, Any]:
    message: dict[str, Any] = {"role": "assistant", "content": content}
    if tool_calls:
        message["tool_calls"] = tool_calls
    return message


def _finish_reasons(span: Span, reasons: Iterable[Any]) -> None:
    names = [name for name in (_name(reason) for reason in reasons) if name]
    if names:
        span.set_attribute("gen_ai.response.finish_reasons", ",".join(names))


def _arguments(raw: str) -> Any:
    """Streamed tool arguments arrive as JSON fragments; keep the text if they do not parse."""
    try:
        return json.loads(raw) if raw else {}
    except ValueError:
        return raw


def _streams(kwargs: Mapping[str, Any]) -> bool:
    return kwargs.get("stream") is True


# -- OpenAI: chat completions --------------------------------------------------------------------


def _openai_chat_request(span: Span, kwargs: Mapping[str, Any]) -> None:
    _model(span, kwargs.get("model"))
    span.set_input({"messages": kwargs.get("messages")})
    _parameters(span, kwargs, _OPENAI_PARAMETERS)


def _openai_cache(span: Span, details: Any) -> None:
    """OpenAI counts cached tokens inside its input count, as the attributes expect."""
    _cache(
        span,
        read=get(details, "cached_tokens"),
        written=get(details, "cache_write_tokens"),
        written_long=get(details, "cache_write_tokens_details", "ttl_12h_tokens"),
    )


def _openai_usage(span: Span, usage: Any) -> None:
    span.set_usage(_int(get(usage, "prompt_tokens")), _int(get(usage, "completion_tokens")))
    _openai_cache(span, get(usage, "prompt_tokens_details"))
    _set(span, "pulse.usage.reasoning_tokens", get(usage, "completion_tokens_details", "reasoning_tokens"))


def _openai_chat_response(span: Span, response: Any) -> None:
    _model(span, get(response, "model"))
    _set(span, "gen_ai.response.id", get(response, "id"))
    _openai_usage(span, get(response, "usage"))
    choices = _items(get(response, "choices"))
    _finish_reasons(span, (get(choice, "finish_reason") for choice in choices))
    messages = []
    for choice in choices:
        message = get(choice, "message")
        calls = [
            {
                "id": get(call, "id"),
                "name": get(call, "function", "name"),
                "arguments": get(call, "function", "arguments"),
            }
            for call in _items(get(message, "tool_calls"))
        ]
        messages.append(_message(get(message, "content") or get(message, "refusal"), calls))
    if messages:
        span.set_output(messages[0] if len(messages) == 1 else messages)


class _OpenAIChatStream:
    def __init__(self) -> None:
        self.model: Any = None
        self.id: Any = None
        self.usage: Any = None
        self.choices: dict[int, dict[str, Any]] = {}

    def add(self, chunk: Any) -> None:
        self.model = get(chunk, "model") or self.model
        self.id = get(chunk, "id") or self.id
        self.usage = get(chunk, "usage") or self.usage  # the last chunk, when include_usage is set
        for choice in _items(get(chunk, "choices")):
            state = self.choices.setdefault(_int(get(choice, "index")) or 0, {"text": [], "tools": {}, "finish": None})
            delta = get(choice, "delta")
            if text := get(delta, "content"):
                state["text"].append(text)
            for call in _items(get(delta, "tool_calls")):
                tool = state["tools"].setdefault(
                    _int(get(call, "index")) or 0, {"id": None, "name": "", "arguments": ""}
                )
                tool["id"] = get(call, "id") or tool["id"]
                tool["name"] += get(call, "function", "name") or ""
                tool["arguments"] += get(call, "function", "arguments") or ""
            state["finish"] = get(choice, "finish_reason") or state["finish"]

    def finish(self, span: Span) -> None:
        _model(span, self.model)
        _set(span, "gen_ai.response.id", self.id)
        if self.usage is not None:
            _openai_usage(span, self.usage)
        ordered = [self.choices[index] for index in sorted(self.choices)]
        _finish_reasons(span, (state["finish"] for state in ordered))
        messages = [
            _message("".join(state["text"]) or None, [state["tools"][i] for i in sorted(state["tools"])])
            for state in ordered
        ]
        if messages:
            span.set_output(messages[0] if len(messages) == 1 else messages)


def _openai_chat_stream(kwargs: Mapping[str, Any]) -> Accumulator | None:
    return _OpenAIChatStream() if _streams(kwargs) else None


# -- OpenAI: responses ---------------------------------------------------------------------------


def _openai_responses_request(span: Span, kwargs: Mapping[str, Any]) -> None:
    _model(span, kwargs.get("model"))
    span.set_input(_drop_none({"instructions": kwargs.get("instructions"), "input": kwargs.get("input")}))
    _parameters(span, kwargs, _OPENAI_PARAMETERS)


def _openai_responses_response(span: Span, response: Any) -> None:
    _model(span, get(response, "model"))
    _set(span, "gen_ai.response.id", get(response, "id"))
    usage = get(response, "usage")
    span.set_usage(_int(get(usage, "input_tokens")), _int(get(usage, "output_tokens")))
    _openai_cache(span, get(usage, "input_tokens_details"))
    _set(span, "pulse.usage.reasoning_tokens", get(usage, "output_tokens_details", "reasoning_tokens"))
    _finish_reasons(span, [get(response, "status")])
    texts: list[str] = []
    calls: list[dict[str, Any]] = []
    for item in _items(get(response, "output")):
        kind = get(item, "type")
        if kind == "message":
            texts.extend(
                get(part, "text") or "" for part in _items(get(item, "content")) if get(part, "type") == "output_text"
            )
        elif kind == "function_call":
            calls.append({"id": get(item, "call_id"), "name": get(item, "name"), "arguments": get(item, "arguments")})
    span.set_output(_message("".join(texts) or None, calls))


class _OpenAIResponsesStream:
    def __init__(self) -> None:
        self.final: Any = None
        self.text: list[str] = []

    def add(self, event: Any) -> None:
        kind = get(event, "type")
        if kind == "response.output_text.delta":
            self.text.append(get(event, "delta") or "")
        elif kind in {"response.completed", "response.incomplete", "response.failed"}:
            self.final = get(event, "response")

    def finish(self, span: Span) -> None:
        if self.final is not None:
            _openai_responses_response(span, self.final)
        elif self.text:
            span.set_output(_message("".join(self.text), []))


def _openai_responses_stream(kwargs: Mapping[str, Any]) -> Accumulator | None:
    return _OpenAIResponsesStream() if _streams(kwargs) else None


# -- OpenAI: embeddings --------------------------------------------------------------------------


def _openai_embeddings_request(span: Span, kwargs: Mapping[str, Any]) -> None:
    _model(span, kwargs.get("model"))
    span.set_input(kwargs.get("input"))


def _openai_embeddings_response(span: Span, response: Any) -> None:
    _model(span, get(response, "model"))
    span.set_usage(_int(get(response, "usage", "prompt_tokens")), None)
    data = _items(get(response, "data"))
    span.set_attribute("pulse.embeddings.count", len(data))
    if data:
        _set(span, "pulse.embeddings.dimensions", len(_items(get(data[0], "embedding"))) or None)


# -- Anthropic: messages -------------------------------------------------------------------------


def _anthropic_request(span: Span, kwargs: Mapping[str, Any]) -> None:
    _model(span, kwargs.get("model"))
    span.set_input(_drop_none({"system": kwargs.get("system"), "messages": kwargs.get("messages")}))
    _parameters(span, kwargs, _ANTHROPIC_PARAMETERS)


def _anthropic_usage(span: Span, usage: Any, *, output_only: bool = False) -> None:
    if not output_only:
        uncached = _int(get(usage, "input_tokens"))
        read = _int(get(usage, "cache_read_input_tokens"))
        written = _int(get(usage, "cache_creation_input_tokens"))
        # Anthropic's input_tokens leaves out what was read from or written to the cache;
        # the span counts the whole prompt, as OpenAI and Google do.
        span.input_tokens = None if uncached is None else uncached + (read or 0) + (written or 0)
        _cache(
            span,
            read=read,
            written=written,
            written_long=get(usage, "cache_creation", "ephemeral_1h_input_tokens"),
        )
    span.output_tokens = _int(get(usage, "output_tokens"))


def _anthropic_response(span: Span, response: Any) -> None:
    _model(span, get(response, "model"))
    _set(span, "gen_ai.response.id", get(response, "id"))
    _anthropic_usage(span, get(response, "usage"))
    _finish_reasons(span, [get(response, "stop_reason")])
    texts: list[str] = []
    calls: list[dict[str, Any]] = []
    for block in _items(get(response, "content")):
        kind = get(block, "type")
        if kind == "text":
            texts.append(get(block, "text") or "")
        elif kind == "tool_use":
            calls.append({"id": get(block, "id"), "name": get(block, "name"), "arguments": get(block, "input")})
    span.set_output(_message("".join(texts) or None, calls))


class _AnthropicStream:
    def __init__(self) -> None:
        self.message: Any = None
        self.usage: Any = None
        self.stop_reason: Any = None
        self.blocks: dict[int, dict[str, Any]] = {}

    def add(self, event: Any) -> None:
        kind = get(event, "type")
        if kind == "message_start":
            self.message = get(event, "message")
        elif kind == "content_block_start":
            block = get(event, "content_block")
            self.blocks[_int(get(event, "index")) or 0] = {
                "type": get(block, "type"),
                "id": get(block, "id"),
                "name": get(block, "name"),
                "parts": [get(block, "text") or ""],
            }
        elif kind == "content_block_delta":
            block = self.blocks.setdefault(
                _int(get(event, "index")) or 0, {"type": "text", "id": None, "name": None, "parts": []}
            )
            delta = get(event, "delta")
            block["parts"].append(get(delta, "text") or get(delta, "partial_json") or "")
        elif kind == "message_delta":
            self.usage = get(event, "usage")
            self.stop_reason = get(event, "delta", "stop_reason") or self.stop_reason

    def finish(self, span: Span) -> None:
        if self.message is not None:
            _model(span, get(self.message, "model"))
            _set(span, "gen_ai.response.id", get(self.message, "id"))
            _anthropic_usage(span, get(self.message, "usage"))
        if self.usage is not None:
            _anthropic_usage(span, self.usage, output_only=True)  # cumulative output count
        _finish_reasons(span, [self.stop_reason])
        texts: list[str] = []
        calls: list[dict[str, Any]] = []
        for index in sorted(self.blocks):
            block = self.blocks[index]
            if block["type"] == "text":
                texts.append("".join(block["parts"]))
            elif block["type"] == "tool_use":
                calls.append(
                    {"id": block["id"], "name": block["name"], "arguments": _arguments("".join(block["parts"]))}
                )
        span.set_output(_message("".join(texts) or None, calls))


def _anthropic_stream(kwargs: Mapping[str, Any]) -> Accumulator | None:
    return _AnthropicStream() if _streams(kwargs) else None


# -- Google Gen AI (Gemini) ----------------------------------------------------------------------


def _gemini_request(span: Span, kwargs: Mapping[str, Any]) -> None:
    _model(span, kwargs.get("model"))
    config = kwargs.get("config")
    span.set_input(_drop_none({"system": get(config, "system_instruction"), "contents": kwargs.get("contents")}))
    _parameters(span, config, _GEMINI_PARAMETERS)


def _gemini_usage(span: Span, usage: Any) -> None:
    candidates = _int(get(usage, "candidates_token_count"))
    thoughts = _int(get(usage, "thoughts_token_count"))
    # Thinking tokens are billed as output tokens.
    output = None if candidates is None and thoughts is None else (candidates or 0) + (thoughts or 0)
    span.set_usage(_int(get(usage, "prompt_token_count")), output)
    _cache(span, read=get(usage, "cached_content_token_count"))
    _set(span, "pulse.usage.reasoning_tokens", thoughts)


def _gemini_parts(candidate: Any, texts: list[str], calls: list[dict[str, Any]]) -> None:
    for part in _items(get(candidate, "content", "parts")):
        if get(part, "thought") is True:
            continue
        if text := get(part, "text"):
            texts.append(text)
        call = get(part, "function_call")
        if call is not None:
            calls.append({"id": get(call, "id"), "name": get(call, "name"), "arguments": get(call, "args")})


def _gemini_response(span: Span, response: Any) -> None:
    # The request's model id is kept for pricing; the served version is an attribute.
    _set(span, "gen_ai.response.model", get(response, "model_version"))
    _set(span, "gen_ai.response.id", get(response, "response_id"))
    _gemini_usage(span, get(response, "usage_metadata"))
    candidates = _items(get(response, "candidates"))
    _finish_reasons(span, (get(candidate, "finish_reason") for candidate in candidates))
    texts: list[str] = []
    calls: list[dict[str, Any]] = []
    if candidates:
        _gemini_parts(candidates[0], texts, calls)
    span.set_output(_message("".join(texts) or None, calls))


class _GeminiStream:
    def __init__(self) -> None:
        self.usage: Any = None
        self.version: Any = None
        self.id: Any = None
        self.reason: Any = None
        self.texts: list[str] = []
        self.calls: list[dict[str, Any]] = []

    def add(self, chunk: Any) -> None:
        self.usage = get(chunk, "usage_metadata") or self.usage  # cumulative; the last one is complete
        self.version = get(chunk, "model_version") or self.version
        self.id = get(chunk, "response_id") or self.id
        candidates = _items(get(chunk, "candidates"))
        if candidates:
            self.reason = get(candidates[0], "finish_reason") or self.reason
            _gemini_parts(candidates[0], self.texts, self.calls)

    def finish(self, span: Span) -> None:
        _set(span, "gen_ai.response.model", self.version)
        _set(span, "gen_ai.response.id", self.id)
        if self.usage is not None:
            _gemini_usage(span, self.usage)
        _finish_reasons(span, [self.reason])
        span.set_output(_message("".join(self.texts) or None, self.calls))


def _always_gemini_stream(_: Mapping[str, Any]) -> Accumulator | None:
    return _GeminiStream()


# -- shapes --------------------------------------------------------------------------------------

_OPENAI_CHAT = Operation("chat", _openai_chat_request, _openai_chat_response, _openai_chat_stream)
_OPENAI_RESPONSES = Operation("chat", _openai_responses_request, _openai_responses_response, _openai_responses_stream)
_OPENAI_EMBEDDINGS = Operation("embeddings", _openai_embeddings_request, _openai_embeddings_response)
_ANTHROPIC_MESSAGES = Operation("chat", _anthropic_request, _anthropic_response, _anthropic_stream)
_GEMINI_GENERATE = Operation("generate_content", _gemini_request, _gemini_response)
_GEMINI_STREAM = Operation("generate_content", _gemini_request, _gemini_response, _always_gemini_stream)

OPENAI = Shape(
    detect=("chat", "completions", "create"),
    routes={
        ("chat", "completions", "create"): _OPENAI_CHAT,
        ("responses", "create"): _OPENAI_RESPONSES,
        ("embeddings", "create"): _OPENAI_EMBEDDINGS,
    },
    rewrap=frozenset({"with_options", "copy"}),
)

ANTHROPIC = Shape(
    detect=("messages", "create"),
    routes={("messages", "create"): _ANTHROPIC_MESSAGES},
    rewrap=frozenset({"with_options", "copy"}),
)

GEMINI = Shape(
    detect=("models", "generate_content"),
    routes={
        ("models", "generate_content"): _GEMINI_GENERATE,
        ("models", "generate_content_stream"): _GEMINI_STREAM,
        ("aio", "models", "generate_content"): _GEMINI_GENERATE,
        ("aio", "models", "generate_content_stream"): _GEMINI_STREAM,
    },
)

SHAPES = (OPENAI, ANTHROPIC, GEMINI)
