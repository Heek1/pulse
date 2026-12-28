"""Stands in for a model, so that the example runs without a provider's key."""

import time
from typing import Any

from langchain_core.language_models import BaseChatModel
from langchain_core.messages import AIMessage, BaseMessage, ToolMessage
from langchain_core.outputs import ChatGeneration, ChatResult


class ScriptedModel(BaseChatModel):
    """Asks for order 1042, then says when it arrives."""

    @property
    def _llm_type(self) -> str:
        return "scripted"

    def _get_ls_params(self, stop: list[str] | None = None, **kwargs: Any) -> Any:
        return {"ls_provider": "openai", "ls_model_name": "gpt-5-mini", "ls_model_type": "chat"}

    def bind_tools(self, tools: Any, **kwargs: Any) -> Any:
        return self

    def _generate(self, messages: list[BaseMessage], *args: Any, **kwargs: Any) -> ChatResult:
        time.sleep(0.3)
        if any(isinstance(message, ToolMessage) for message in messages):
            answer = AIMessage("Order 1042 has shipped and arrives tomorrow.")
            tokens = (164, 14)
        else:
            call = {"name": "get_order", "args": {"number": 1042}, "id": "call-1"}
            answer = AIMessage("", tool_calls=[call])
            tokens = (121, 18)
        answer.usage_metadata = {
            "input_tokens": tokens[0],
            "output_tokens": tokens[1],
            "total_tokens": sum(tokens),
        }
        return ChatResult(generations=[ChatGeneration(message=answer)])
