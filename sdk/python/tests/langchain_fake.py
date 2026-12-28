"""
A stand-in for the parts of ``langchain-core`` that ``pulse.langchain`` touches.

LangChain pulls in MPL-2.0 packages, which the project's licence policy excludes even
from tests (decision 0013). So the suite reports runs the way LangChain and LangGraph do
(names, tags and metadata copied from what they send), and ``test_langchain_real.py``
checks the same behaviour against the real thing wherever it is installed.
"""

from __future__ import annotations

import sys
from collections.abc import Iterator
from contextlib import contextmanager
from contextvars import ContextVar
from importlib.util import find_spec
from types import ModuleType, SimpleNamespace
from typing import Any
from uuid import UUID, uuid4


class BaseCallbackHandler:
    run_inline = False


class BaseMessage:
    def __init__(self, type: str, content: Any, **fields: Any) -> None:  # noqa: A002 - LangChain's name
        self.type = type
        self.content = content
        self.__dict__.update(fields)


def convert_to_messages(messages: list[Any]) -> list[BaseMessage]:
    converted = []
    for message in messages:
        if isinstance(message, str):
            converted.append(BaseMessage("human", message))
        elif isinstance(message, tuple):
            role, content = message
            converted.append(BaseMessage(str({"user": "human", "assistant": "ai"}.get(role, role)), content))
        elif isinstance(message, BaseMessage):
            converted.append(message)
        else:
            raise NotImplementedError(f"Unsupported message type: {type(message)}")
    return converted


var_child_runnable_config: ContextVar[dict[str, Any] | None] = ContextVar("child_runnable_config", default=None)
hooks: list[Any] = []


def register_configure_hook(variable: Any, inheritable: bool, handle_class: Any = None) -> None:
    hooks.append((variable, inheritable, handle_class))


def install() -> bool:
    """Puts the stand-in where ``langchain_core`` would be; ``False`` when that is installed."""
    if find_spec("langchain_core") is not None:
        return False
    modules: dict[str, dict[str, Any]] = {
        "langchain_core": {},
        "langchain_core.callbacks": {"BaseCallbackHandler": BaseCallbackHandler},
        "langchain_core.messages": {"BaseMessage": BaseMessage, "convert_to_messages": convert_to_messages},
        "langchain_core.runnables": {},
        "langchain_core.runnables.config": {"var_child_runnable_config": var_child_runnable_config},
        "langchain_core.tracers": {},
        "langchain_core.tracers.context": {"register_configure_hook": register_configure_hook},
    }
    for name, members in modules.items():
        module = ModuleType(name)
        module.__dict__.update(members)
        sys.modules[name] = module
    return True


class Step:
    """A run in progress. What is assigned to ``answer`` is what the run returns."""

    def __init__(self, run_id: UUID) -> None:
        self.run_id = run_id
        self.answer: Any = None
        self.about: dict[str, Any] = {}


@contextmanager
def run(
    handler: Any,
    kind: str,
    asked: Any,
    *,
    serialized: dict[str, Any] | None = None,
    tags: tuple[str, ...] = (),
    metadata: dict[str, Any] | None = None,
    **about: Any,
) -> Iterator[Step]:
    """
    Reports one run to ``handler``: its start, then its end or its error. Runs inside the
    block are its children, found through ``var_child_runnable_config`` as in LangChain.
    """
    config = var_child_runnable_config.get()
    parent = config["callbacks"].parent_run_id if config else None
    step = Step(uuid4())
    common: dict[str, Any] = {"run_id": step.run_id, "parent_run_id": parent, "tags": list(tags)}
    getattr(handler, f"on_{kind}_start")(serialized, asked, metadata=metadata or {}, **common, **about)
    token = var_child_runnable_config.set({"callbacks": SimpleNamespace(parent_run_id=step.run_id)})
    ended = "llm" if kind == "chat_model" else kind
    try:
        yield step
    except BaseException as error:
        getattr(handler, f"on_{ended}_error")(error, **common, **step.about)
        raise
    else:
        getattr(handler, f"on_{ended}_end")(step.answer, **common, **step.about)
    finally:
        var_child_runnable_config.reset(token)
