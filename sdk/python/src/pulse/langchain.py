"""
LangChain and LangGraph: every run becomes a trace, with its model calls, tools,
retrievers and graph nodes.

    import pulse.langchain

    pulse.init(api_key="pk_...")
    pulse.langchain.instrument()            # everything LangChain runs from here on

    # or one call at a time
    chain.invoke(question, config={"callbacks": [pulse.langchain.PulseCallbackHandler()]})

Prompts and answers go through Privacy Shield like those of a wrapped client. Steps the
application records itself (``pulse.span``, a wrapped client) inside a tool or a node are
nested under it, and a run inside ``pulse.trace`` joins that trace.

This module needs ``langchain-core``; the rest of the SDK does not.
"""

from __future__ import annotations

import json
import logging
import threading
import time
from collections import OrderedDict
from collections.abc import Callable, Iterable, Mapping, Sequence
from contextvars import ContextVar
from dataclasses import dataclass
from functools import wraps
from typing import Any, TypeVar, cast
from uuid import UUID

import pulse
from pulse._providers import CACHE_READ, CACHE_WRITE, CACHE_WRITE_LONG, get
from pulse._span import Span, TraceInfo
from pulse._tracer import follow

try:
    from langchain_core.callbacks import BaseCallbackHandler
    from langchain_core.messages import BaseMessage, convert_to_messages
    from langchain_core.runnables.config import var_child_runnable_config
    from langchain_core.tracers.context import register_configure_hook
except ImportError as error:  # pragma: no cover - the tests install LangChain
    raise ImportError("pulse.langchain needs LangChain: pip install langchain-core") from error

__all__ = ["PulseCallbackHandler", "instrument"]

logger = logging.getLogger("pulse")

F = TypeVar("F", bound=Callable[..., None])

# LangChain's names for providers, where they differ from the price list's.
_PROVIDERS = {
    "azure": "openai",
    "azure_openai": "openai",
    "google_genai": "google",
    "google_vertexai": "google",
    "google_anthropic_vertex": "anthropic",
    "mistralai": "mistral",
    "x-ai": "xai",
}
# These sell other providers' models, named like "openai/gpt-5".
_RESELLERS = {"gateway", "openrouter"}
_PARAMETERS = {
    "temperature": "gen_ai.request.temperature",
    "top_p": "gen_ai.request.top_p",
    "top_k": "gen_ai.request.top_k",
    "max_tokens": "gen_ai.request.max_tokens",
    "max_completion_tokens": "gen_ai.request.max_tokens",
    "max_output_tokens": "gen_ai.request.max_tokens",
    "seed": "gen_ai.request.seed",
}
_ROLES = {"human": "user", "ai": "assistant"}
_SESSION_KEYS = ("session_id", "conversation_id", "thread_id")
_USER_KEYS = ("user_ref", "user_id")

# LangChain tags the steps of its sequences, maps and graphs with these.
_INTERNAL_TAGS = ("seq:step", "map:key", "graph:step", "langsmith:")
_GRAPH_NODE = "graph:step"

_MAX_RUNS = 10_000
"""Runs that never end, such as a stream nobody reads to its end, are forgotten past this many."""


@dataclass(slots=True)
class _Run:
    span: Span
    started: float
    own: bool
    """False for a skipped run, which stands for the nearest recorded run around it."""
    first_token: bool = False


# Shared by all handlers, so that a run is found whichever of them saw it start.
_runs: OrderedDict[UUID, _Run] = OrderedDict()
_lock = threading.Lock()


def _safe(method: F) -> F:
    """A problem in Pulse is a line in the log, never an exception in a chain."""

    @wraps(method)
    def call(*args: Any, **kwargs: Any) -> None:
        try:
            method(*args, **kwargs)
        except Exception:
            logger.exception("pulse: could not record a LangChain event (%s)", method.__name__)

    return cast(F, call)


class PulseCallbackHandler(BaseCallbackHandler):
    """Records what LangChain and LangGraph run. Pass it in ``config={"callbacks": [...]}``."""

    # In async code, run where the step runs instead of in a thread: the context tells the parent.
    run_inline = True

    # -- chains and graph nodes ----------------------------------------------------------------

    @_safe
    def on_chain_start(
        self,
        serialized: dict[str, Any] | None,
        inputs: Any,
        *,
        run_id: UUID,
        parent_run_id: UUID | None = None,
        tags: list[str] | None = None,
        metadata: dict[str, Any] | None = None,
        **kwargs: Any,
    ) -> None:
        name = _name(serialized, kwargs, "chain")
        parent = _find(parent_run_id)
        if parent is not None and _is_plumbing(name, kwargs.get("run_type"), tags, metadata):
            _remember(run_id, _Run(parent.span, time.perf_counter(), own=False))
            return
        if parent is not None and _is_node(tags) and parent.span.kind == "chain":
            parent.span.kind = "agent"  # what has nodes is a graph
        _start(
            run_id,
            parent,
            name=name,
            kind="chain",
            asked=_plain(inputs),
            tags=tags,
            metadata=metadata,
        )

    @_safe
    def on_chain_end(self, outputs: Any, *, run_id: UUID, **kwargs: Any) -> None:
        # A streamed chain gets its input while it runs, so LangChain names it only here.
        inputs = kwargs.get("inputs")
        run = _finish_run(run_id)
        if run is not None:
            if inputs is not None and _is_blank(run.span.input):
                run.span.set_input(_plain(inputs))
            run.span.set_output(_answer(outputs))
            _finish(run.span)

    @_safe
    def on_chain_error(self, error: BaseException, *, run_id: UUID, **kwargs: Any) -> None:
        _fail(run_id, error)

    # -- model calls ---------------------------------------------------------------------------

    @_safe
    def on_chat_model_start(
        self,
        serialized: dict[str, Any] | None,
        messages: list[list[BaseMessage]],
        *,
        run_id: UUID,
        parent_run_id: UUID | None = None,
        tags: list[str] | None = None,
        metadata: dict[str, Any] | None = None,
        **kwargs: Any,
    ) -> None:
        asked = {"messages": _plain(messages[0] if len(messages) == 1 else messages)}
        _start_call(run_id, parent_run_id, operation="chat", asked=asked, tags=tags, metadata=metadata, about=kwargs)

    @_safe
    def on_llm_start(
        self,
        serialized: dict[str, Any] | None,
        prompts: list[str],
        *,
        run_id: UUID,
        parent_run_id: UUID | None = None,
        tags: list[str] | None = None,
        metadata: dict[str, Any] | None = None,
        **kwargs: Any,
    ) -> None:
        asked = prompts[0] if len(prompts) == 1 else prompts
        _start_call(
            run_id, parent_run_id, operation="text_completion", asked=asked, tags=tags, metadata=metadata, about=kwargs
        )

    @_safe
    def on_llm_new_token(self, token: Any, *, run_id: UUID, **kwargs: Any) -> None:
        _first_token(run_id)

    @_safe
    def on_stream_event(self, event: Any, *, run_id: UUID, **kwargs: Any) -> None:
        _first_token(run_id)

    @_safe
    def on_llm_end(self, response: Any, *, run_id: UUID, **kwargs: Any) -> None:
        run = _finish_run(run_id)
        if run is not None:
            _read_response(run.span, response)
            _finish(run.span)

    @_safe
    def on_llm_error(self, error: BaseException, *, run_id: UUID, **kwargs: Any) -> None:
        run = _find(run_id)
        if run is not None and run.own and kwargs.get("response") is not None:
            _read_response(run.span, kwargs["response"])  # what a broken stream had said so far
        _fail(run_id, error)

    # -- tools and retrievers ------------------------------------------------------------------

    @_safe
    def on_tool_start(
        self,
        serialized: dict[str, Any] | None,
        input_str: str,
        *,
        run_id: UUID,
        parent_run_id: UUID | None = None,
        tags: list[str] | None = None,
        metadata: dict[str, Any] | None = None,
        inputs: dict[str, Any] | None = None,
        **kwargs: Any,
    ) -> None:
        asked = _plain(inputs) if inputs is not None else input_str
        name = _name(serialized, kwargs, "tool")
        _start(run_id, _find(parent_run_id), name=name, kind="tool", asked=asked, tags=tags, metadata=metadata)

    @_safe
    def on_tool_end(self, output: Any, *, run_id: UUID, **kwargs: Any) -> None:
        run = _finish_run(run_id)
        if run is not None:
            # A tool called by a model answers with a message; what it says is the result.
            result = output.content if isinstance(output, BaseMessage) else _plain(output)
            run.span.set_output(_parsed(result))
            if get(output, "status") == "error":
                run.span.record_error(str(result))
            _finish(run.span)

    @_safe
    def on_tool_error(self, error: BaseException, *, run_id: UUID, **kwargs: Any) -> None:
        _fail(run_id, error)

    @_safe
    def on_retriever_start(
        self,
        serialized: dict[str, Any] | None,
        query: str,
        *,
        run_id: UUID,
        parent_run_id: UUID | None = None,
        tags: list[str] | None = None,
        metadata: dict[str, Any] | None = None,
        **kwargs: Any,
    ) -> None:
        name = _name(serialized, kwargs, "retriever")
        _start(run_id, _find(parent_run_id), name=name, kind="retrieval", asked=query, tags=tags, metadata=metadata)

    @_safe
    def on_retriever_end(self, documents: Sequence[Any], *, run_id: UUID, **kwargs: Any) -> None:
        run = _finish_run(run_id)
        if run is not None:
            run.span.set_output(
                [{"content": get(found, "page_content"), "metadata": get(found, "metadata")} for found in documents]
            )
            run.span.set_attribute("pulse.retrieval.documents", len(documents))
            _finish(run.span)

    @_safe
    def on_retriever_error(self, error: BaseException, *, run_id: UUID, **kwargs: Any) -> None:
        _fail(run_id, error)


# The handler is the variable's default, so it is there in every thread and task. It holds no state.
_everywhere: ContextVar[PulseCallbackHandler | None] = ContextVar(
    "pulse_langchain",
    default=PulseCallbackHandler(),  # noqa: B039
)
_instrumented = threading.Event()


def instrument() -> None:
    """
    Records everything LangChain and LangGraph run in this process, without passing a
    handler to each call. Calling it again changes nothing, and neither does a handler
    passed as well: a run is recorded once.
    """
    with _lock:
        if not _instrumented.is_set():
            register_configure_hook(_everywhere, inheritable=True, handle_class=PulseCallbackHandler)
            _instrumented.set()


# -- runs ----------------------------------------------------------------------------------------


def _find(run_id: UUID | None) -> _Run | None:
    if run_id is None:
        return None
    with _lock:
        return _runs.get(run_id)


def _remember(run_id: UUID, run: _Run) -> None:
    with _lock:
        _runs[run_id] = run
        if len(_runs) > _MAX_RUNS:
            _runs.popitem(last=False)


def _finish_run(run_id: UUID) -> _Run | None:
    """Forgets a run that ended; ``None`` when it was skipped or never seen."""
    with _lock:
        run = _runs.pop(run_id, None)
    return run if run is not None and run.own else None


def _running() -> Span | None:
    """The span of the step LangChain is running in this context."""
    config = var_child_runnable_config.get()
    callbacks = config.get("callbacks") if config else None
    run = _find(getattr(callbacks, "parent_run_id", None))
    return run.span if run is not None else None


follow(_running)


def _start(
    run_id: UUID,
    parent: _Run | None,
    *,
    name: str,
    kind: str,
    asked: Any,
    tags: Iterable[str] | None,
    metadata: Mapping[str, Any] | None,
) -> Span:
    span = pulse._client.tracer.start(
        name, kind, _trace(name, tags, metadata or {}), parent.span if parent is not None else None
    )
    span.set_input(asked)
    _remember(run_id, _Run(span, time.perf_counter(), own=True))
    return span


def _finish(span: Span) -> None:
    pulse._client.tracer.finish(span)


def _fail(run_id: UUID, error: BaseException) -> None:
    run = _finish_run(run_id)
    if run is None:
        return
    if any(base.__name__ == "GraphBubbleUp" for base in type(error).__mro__):
        # How LangGraph pauses for a person or jumps to another graph: not a failure.
        run.span.set_attribute("langgraph.interrupted", True)
    elif isinstance(error, GeneratorExit):
        run.span.set_attribute("pulse.stream.incomplete", True)  # the app stopped reading
    else:
        run.span.record_error(error)
    _finish(run.span)


def _trace(name: str, tags: Iterable[str] | None, metadata: Mapping[str, Any]) -> TraceInfo:
    """What the run's config says about the whole trace; used only when the run starts one."""

    def first(keys: Iterable[str]) -> str | None:
        return next((str(metadata[key]) for key in keys if metadata.get(key)), None)

    return TraceInfo(
        name=name,
        user_ref=first(_USER_KEYS),
        session_ref=first(_SESSION_KEYS),
        tags=[tag for tag in tags or () if not tag.startswith(_INTERNAL_TAGS)],
    )


def _name(serialized: Mapping[str, Any] | None, kwargs: Mapping[str, Any], default: str) -> str:
    if kwargs.get("name"):
        return str(kwargs["name"])
    if serialized:
        if serialized.get("name"):
            return str(serialized["name"])
        path = serialized.get("id")
        if path:
            return str(path[-1])
    return default


def _is_node(tags: Iterable[str] | None) -> bool:
    return any(tag.startswith(_GRAPH_NODE) for tag in tags or ())


def _is_plumbing(name: str, run_type: Any, tags: list[str] | None, metadata: Mapping[str, Any] | None) -> bool:
    """Runs that only pass values along: templates, parsers, unnamed sequences, and what makes up a graph node."""
    if run_type in ("prompt", "parser") or name.startswith("Runnable"):
        return True
    in_node = bool(metadata and metadata.get("langgraph_node")) and not _is_node(tags)
    return in_node and any(tag.startswith("seq:step") for tag in tags or ())


# -- model calls ---------------------------------------------------------------------------------


def _start_call(
    run_id: UUID,
    parent_run_id: UUID | None,
    *,
    operation: str,
    asked: Any,
    tags: list[str] | None,
    metadata: dict[str, Any] | None,
    about: Mapping[str, Any],
) -> None:
    described = metadata or {}
    parameters = about.get("invocation_params") or {}
    model = described.get("ls_model_name") or parameters.get("model") or parameters.get("model_name")
    name = f"{operation} {model}" if model else operation
    span = _start(run_id, _find(parent_run_id), name=name, kind="llm", asked=asked, tags=tags, metadata=metadata)
    _identify(span, described.get("ls_provider"), model)
    for key, attribute in _PARAMETERS.items():
        value = parameters.get(key)
        if isinstance(value, int | float) and not isinstance(value, bool):
            span.set_attribute(attribute, value)


def _identify(span: Span, provider: Any, model: Any) -> None:
    """Names a call's provider and model as the price list does."""
    name = _PROVIDERS.get(str(provider).lower(), str(provider).lower()) if provider else None
    known = str(model).removeprefix("models/") if model else ""
    owner, slash, alone = known.partition("/")
    owner = _PROVIDERS.get(owner, owner) if slash else ""
    if name in _RESELLERS and owner:
        name = owner
    if owner and owner == name:
        known = alone
    span.model = known or span.model
    span.provider = name or span.provider


def _first_token(run_id: UUID) -> None:
    run = _find(run_id)
    if run is None or not run.own or run.first_token:
        return
    run.first_token = True
    run.span.set_attribute("pulse.stream", True)
    run.span.set_attribute("pulse.time_to_first_token_ms", round((time.perf_counter() - run.started) * 1000, 1))


def _read_response(span: Span, response: Any) -> None:
    generations = [generation for batch in get(response, "generations") or [] for generation in batch]
    messages = [
        message for message in (get(generation, "message") for generation in generations) if message is not None
    ]
    if messages:
        answers = [_plain(message) for message in messages]
    else:
        answers = [{"role": "assistant", "content": get(generation, "text")} for generation in generations]
    if answers:
        span.set_output(answers[0] if len(answers) == 1 else answers)

    about = get(messages[0], "response_metadata") if messages else None
    model = get(about, "model_name") or get(about, "model") or get(response, "llm_output", "model_name")
    if isinstance(model, str) and model:
        _identify(span, span.provider, model)
    reason = get(about, "finish_reason") or get(about, "stop_reason")
    if isinstance(reason, str):
        span.set_attribute("gen_ai.response.finish_reasons", reason)

    usage = next((found for found in (get(message, "usage_metadata") for message in messages) if found), None)
    if usage is not None:
        span.set_usage(get(usage, "input_tokens"), get(usage, "output_tokens"))
        details = get(usage, "input_token_details")
        _count(span, CACHE_READ, get(details, "cache_read"))
        # Anthropic's writes are split by how long they live; the plain count is then zero.
        short, long = get(details, "ephemeral_5m_input_tokens"), get(details, "ephemeral_1h_input_tokens")
        _count(span, CACHE_WRITE, (get(details, "cache_creation") or 0) or (short or 0) + (long or 0))
        _count(span, CACHE_WRITE_LONG, long)
        _count(span, "pulse.usage.reasoning_tokens", get(usage, "output_token_details", "reasoning"))
        return
    counted = get(response, "llm_output", "token_usage")
    if counted:
        span.set_usage(get(counted, "prompt_tokens"), get(counted, "completion_tokens"))


def _count(span: Span, key: str, value: Any) -> None:
    if isinstance(value, int) and not isinstance(value, bool) and value > 0:
        span.set_attribute(key, value)


# -- content -------------------------------------------------------------------------------------


def _parsed(value: Any) -> Any:
    """What a tool returned: LangChain hands objects to the model as JSON text."""
    if isinstance(value, str) and value.lstrip()[:1] in ("{", "["):
        try:
            return json.loads(value)
        except (ValueError, RecursionError):
            pass
    return value


def _plain(value: Any) -> Any:
    """LangChain's messages in the shape the SDK records for every provider; other values as they are."""
    if isinstance(value, BaseMessage):
        message: dict[str, Any] = {
            "role": _ROLES.get(value.type, getattr(value, "role", value.type)),
            "content": value.content,
        }
        calls = getattr(value, "tool_calls", None)
        if calls:
            message["tool_calls"] = [
                {"id": call.get("id"), "name": call.get("name"), "arguments": call.get("args")} for call in calls
            ]
        if get(value, "tool_call_id"):
            message["tool_call_id"] = get(value, "tool_call_id")
        return message
    if isinstance(value, Mapping):
        return {key: _conversation(item) if key == "messages" else _plain(item) for key, item in value.items()}
    if isinstance(value, list | tuple):
        return [_plain(item) for item in value]
    return value


def _conversation(messages: Any) -> Any:
    """Messages can also be given as ``("user", "Hi")`` or plain text; they are recorded alike."""
    try:
        given = messages if isinstance(messages, list | tuple) else [messages]
        return [_plain(message) for message in convert_to_messages(given)]
    except Exception:  # noqa: BLE001 - not messages after all
        return [_plain(item) for item in messages] if isinstance(messages, list | tuple) else _plain(messages)


def _answer(outputs: Any) -> Any:
    """A graph returns its whole conversation; its last message is the answer."""
    if isinstance(outputs, Mapping) and set(outputs) == {"messages"}:
        messages = outputs["messages"]
        if isinstance(messages, list | tuple) and messages and isinstance(messages[-1], BaseMessage):
            return _plain(messages[-1])
    return _plain(outputs)


def _is_blank(value: Any) -> bool:
    return value is None or value in ({"input": ""}, "", {})
