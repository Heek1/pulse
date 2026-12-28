"""
``pulse.langchain`` with LangChain and LangGraph themselves, and a model that answers from
a script. Skipped where they are not installed, as in CI (see ``langchain_fake.py``):

    pip install langchain-core langgraph && python -m pytest tests/test_langchain_real.py
"""

from __future__ import annotations

import asyncio
from collections.abc import Iterator
from typing import Any, TypedDict, cast

import pytest

pytest.importorskip("langgraph.graph", reason="LangChain is not installed")

from langchain_core.callbacks import CallbackManagerForRetrieverRun
from langchain_core.documents import Document
from langchain_core.language_models import BaseChatModel, FakeListLLM
from langchain_core.messages import AIMessage, AIMessageChunk, BaseMessage
from langchain_core.output_parsers import JsonOutputParser, StrOutputParser
from langchain_core.outputs import ChatGeneration, ChatGenerationChunk, ChatResult
from langchain_core.prompts import ChatPromptTemplate
from langchain_core.retrievers import BaseRetriever
from langchain_core.runnables import Runnable, RunnableConfig, RunnableLambda
from langchain_core.tools import ToolException, tool
from langchain_core.tracers import context as langchain_hooks
from langgraph.checkpoint.memory import InMemorySaver
from langgraph.graph import END, START, MessagesState, StateGraph
from langgraph.prebuilt import ToolNode, tools_condition
from langgraph.types import interrupt

import pulse
import pulse.langchain
from pulse.langchain import PulseCallbackHandler

from .conftest import FakeTransport, sent

USAGE = {
    "input_tokens": 1200,
    "output_tokens": 34,
    "total_tokens": 1234,
    "input_token_details": {"cache_read": 1000, "cache_creation": 0, "ephemeral_1h_input_tokens": 100},
    "output_token_details": {"reasoning": 20},
}


class ScriptedModel(BaseChatModel):
    """Answers with the next of ``answers``; an exception among them is raised."""

    answers: list[Any]
    provider: str = "azure"

    @property
    def _llm_type(self) -> str:
        return "scripted"

    @property
    def _identifying_params(self) -> dict[str, Any]:
        return {"model": "gpt-4.1-mini", "temperature": 0.2, "max_tokens": 500}

    def _get_ls_params(self, stop: list[str] | None = None, **kwargs: Any) -> Any:
        return {"ls_provider": self.provider, "ls_model_name": "gpt-4.1-mini", "ls_model_type": "chat"}

    def bind_tools(self, tools: Any, **kwargs: Any) -> Any:
        return self

    def _next(self) -> AIMessage:
        answer = self.answers.pop(0)
        if isinstance(answer, BaseException):
            raise answer
        return answer if isinstance(answer, AIMessage) else say(answer)

    def _generate(self, messages: list[BaseMessage], *args: Any, **kwargs: Any) -> ChatResult:
        return ChatResult(generations=[ChatGeneration(message=self._next())])

    def _stream(self, messages: list[BaseMessage], *args: Any, **kwargs: Any) -> Iterator[ChatGenerationChunk]:
        answer = self._next()
        for word in str(answer.content).split(" "):
            yield ChatGenerationChunk(message=AIMessageChunk(content=word + " "))
        yield ChatGenerationChunk(
            message=AIMessageChunk(
                content="", usage_metadata=answer.usage_metadata, response_metadata=answer.response_metadata
            )
        )


def say(text: str, **kwargs: Any) -> AIMessage:
    about = {"model_name": "gpt-4.1-mini-2025-04-14", "finish_reason": "stop"}
    return AIMessage(content=text, usage_metadata=USAGE, response_metadata=about, **kwargs)


@tool
def get_order(number: int) -> str:
    """Find an order."""
    with pulse.span("query orders", kind="retrieval"):
        return f"Order {number} shipped"


def handler(**config: Any) -> RunnableConfig:
    return cast("RunnableConfig", {"callbacks": [PulseCallbackHandler()], **config})


def tree(spans: list[dict[str, Any]]) -> dict[str, str | None]:
    """Each span's name with its parent's."""
    names = {span["spanId"]: span["name"] for span in spans}
    return {span["name"]: names.get(span.get("parentSpanId", "")) for span in spans}


def by_name(transport: FakeTransport) -> dict[str, dict[str, Any]]:
    return {span["name"]: span for span in sent(transport)}


def test_a_chain_is_a_trace_with_its_model_call_and_no_plumbing(transport: FakeTransport) -> None:
    prompt = ChatPromptTemplate.from_messages([("system", "Be brief."), ("user", "{question}")])
    chain = prompt | ScriptedModel(answers=["It ships tomorrow."]) | StrOutputParser()

    config = handler(run_name="answer", tags=["beta"], metadata={"session_id": "chat-1", "user_id": "user-7"})
    assert chain.invoke({"question": "Where is order 7?"}, config) == "It ships tomorrow."

    spans = by_name(transport)
    assert tree(list(spans.values())) == {"answer": None, "chat gpt-4.1-mini": "answer"}
    root, call = spans["answer"], spans["chat gpt-4.1-mini"]
    assert root["kind"] == "chain"
    assert root["trace"] == {"name": "answer", "userRef": "user-7", "sessionRef": "chat-1", "tags": ["beta"]}
    assert root["input"] == {"question": "Where is order 7?"}
    assert root["output"] == "It ships tomorrow."
    assert call["kind"] == "llm"
    assert (call["provider"], call["model"]) == ("openai", "gpt-4.1-mini-2025-04-14")
    assert (call["inputTokens"], call["outputTokens"]) == (1200, 34)
    assert call["input"] == {
        "messages": [{"role": "system", "content": "Be brief."}, {"role": "user", "content": "Where is order 7?"}]
    }
    assert call["output"] == {"role": "assistant", "content": "It ships tomorrow."}
    assert call["attributes"] == {
        "gen_ai.request.temperature": 0.2,
        "gen_ai.request.max_tokens": 500,
        "gen_ai.response.finish_reasons": "stop",
        "gen_ai.usage.cache_read.input_tokens": 1000,
        "gen_ai.usage.cache_creation.input_tokens": 100,
        "pulse.usage.cache_creation.long_input_tokens": 100,
        "pulse.usage.reasoning_tokens": 20,
    }


def test_a_streamed_chain_records_its_question_and_the_first_token(transport: FakeTransport) -> None:
    prompt = ChatPromptTemplate.from_messages([("user", "{question}")])
    chain = prompt | ScriptedModel(answers=["It ships tomorrow."]) | StrOutputParser()

    assert "".join(chain.stream({"question": "Where?"}, handler(run_name="answer"))) == "It ships tomorrow. "

    spans = by_name(transport)
    assert spans["answer"]["input"] == {"question": "Where?"}
    assert spans["answer"]["output"] == "It ships tomorrow. "
    call = spans["chat gpt-4.1-mini"]
    assert call["attributes"]["pulse.stream"] is True
    assert call["attributes"]["pulse.time_to_first_token_ms"] >= 0
    assert (call["inputTokens"], call["outputTokens"]) == (1200, 34)


def test_a_stream_nobody_reads_to_the_end_is_not_a_failure(transport: FakeTransport) -> None:
    stream = ScriptedModel(answers=["It ships tomorrow."]).stream("Where?", handler())
    next(stream)
    stream.close()  # type: ignore[attr-defined]

    [call] = sent(transport)
    assert call["status"] == "ok"
    assert call["attributes"]["pulse.stream.incomplete"] is True


def agent(model: BaseChatModel, tools: Any = (get_order,)) -> Any:
    def ask(state: MessagesState) -> dict[str, Any]:
        return {"messages": [model.invoke(state["messages"])]}

    graph = StateGraph(MessagesState)
    graph.add_node("model", ask)
    graph.add_node("tools", ToolNode(list(tools)))
    graph.add_edge(START, "model")
    graph.add_conditional_edges("model", tools_condition)
    graph.add_edge("tools", "model")
    return graph.compile(name="support")


def use(name: str, **arguments: Any) -> AIMessage:
    return say("", tool_calls=[{"name": name, "args": arguments, "id": "call-1"}])


def test_a_graph_is_an_agent_with_nodes_and_tools(transport: FakeTransport) -> None:
    graph = agent(ScriptedModel(answers=[use("get_order", number=7), "It shipped."]))

    graph.invoke({"messages": [("user", "Where is order 7?")]}, handler(configurable={"thread_id": "t-1"}))

    spans = sent(transport)
    names = {span["spanId"]: span["name"] for span in spans}
    assert sorted((span["name"], span["kind"], names.get(span.get("parentSpanId", ""), "")) for span in spans) == [
        ("chat gpt-4.1-mini", "llm", "model"),
        ("chat gpt-4.1-mini", "llm", "model"),
        ("get_order", "tool", "tools"),
        ("model", "chain", "support"),
        ("model", "chain", "support"),
        ("query orders", "retrieval", "get_order"),
        ("support", "agent", ""),
        ("tools", "chain", "support"),
    ]
    assert len({span["traceId"] for span in spans}) == 1
    root = next(span for span in spans if span["name"] == "support")
    assert root["input"] == {"messages": [{"role": "user", "content": "Where is order 7?"}]}
    assert root["output"] == {"role": "assistant", "content": "It shipped."}
    call = next(span for span in spans if span["name"] == "get_order")
    assert (call["input"], call["output"]) == ({"number": 7}, "Order 7 shipped")
    asked = next(span for span in spans if span["kind"] == "llm")
    assert asked["output"]["tool_calls"] == [{"id": "call-1", "name": "get_order", "arguments": {"number": 7}}]


def test_an_async_graph_nests_the_same_way(transport: FakeTransport) -> None:
    graph = agent(ScriptedModel(answers=[use("get_order", number=7), "It shipped."]))

    async def both() -> None:
        await graph.ainvoke({"messages": "Where is order 7?"}, handler())

    asyncio.run(both())

    assert tree(sent(transport)) == {
        "support": None,
        "model": "support",
        "tools": "support",
        "chat gpt-4.1-mini": "model",
        "get_order": "tools",
        "query orders": "get_order",
    }


def test_parallel_runs_do_not_mix(transport: FakeTransport) -> None:
    async def answer(name: str) -> None:
        async def look_up(question: str) -> str:
            async with pulse.span(f"look up {name}"):
                await asyncio.sleep(0)
                return question

        step: Runnable[str, str] = RunnableLambda(look_up)
        await step.ainvoke("?", handler(run_name=name))

    async def main() -> None:
        async with pulse.trace("batch"):
            await asyncio.gather(*(answer(str(index)) for index in range(5)))

    asyncio.run(main())

    assert tree(sent(transport)) == {
        "batch": None,
        **{str(index): "batch" for index in range(5)},
        **{f"look up {index}": str(index) for index in range(5)},
    }


def test_a_run_joins_the_trace_around_it_and_carries_the_prompt_version(transport: FakeTransport) -> None:
    with pulse.trace("ticket"), pulse.prompt("support", version="v3"):
        ScriptedModel(answers=["Hi"]).invoke("Hello", handler(metadata={"session_id": "ignored"}))

    spans = by_name(transport)
    assert tree(list(spans.values())) == {"ticket": None, "chat gpt-4.1-mini": "ticket"}
    call = spans["chat gpt-4.1-mini"]
    assert "trace" not in call
    assert call["attributes"]["gen_ai.prompt.name"] == "support"


def test_content_is_masked(transport: FakeTransport) -> None:
    ScriptedModel(answers=["Write to jane@example.com"]).invoke("I am jane@example.com", handler())

    [call] = sent(transport)
    assert "jane@example.com" not in str(call)
    assert call["attributes"]["pulse.privacy.email"] == 2


class Shelf(BaseRetriever):
    def _get_relevant_documents(self, query: str, *, run_manager: CallbackManagerForRetrieverRun) -> list[Document]:
        if query == "fail":
            raise ConnectionError("no database")
        return [Document("Refunds take 5 days.", metadata={"source": "faq.md"})]


def test_a_retriever_records_what_it_found(transport: FakeTransport) -> None:
    Shelf().invoke("refunds", handler())
    with pytest.raises(ConnectionError):
        Shelf().invoke("fail", handler())

    found, failed = sent(transport)
    assert (found["name"], found["kind"], found["input"]) == ("Shelf", "retrieval", "refunds")
    assert found["output"] == [{"content": "Refunds take 5 days.", "metadata": {"source": "faq.md"}}]
    assert found["attributes"]["pulse.retrieval.documents"] == 1
    assert failed["errorMessage"] == "ConnectionError: no database"


def test_failures_are_recorded_where_they_happened(transport: FakeTransport) -> None:
    @tool
    def broken() -> str:
        """Fails."""
        raise ValueError("no such order")

    with pytest.raises(TimeoutError):
        ScriptedModel(answers=[TimeoutError("too slow")]).invoke("Hello", handler())
    with pytest.raises(ValueError, match="no such order"):
        broken.invoke({}, handler())
    parsed = ScriptedModel(answers=["not json"]) | JsonOutputParser()
    with pytest.raises(Exception, match="not json"):
        parsed.invoke("Hello", handler(run_name="parse"))

    model, tool_call, answered, chain = sent(transport)
    assert (model["status"], model["errorMessage"]) == ("error", "TimeoutError: too slow")
    assert tool_call["errorMessage"] == "ValueError: no such order"
    assert answered["status"] == "ok"
    assert (chain["name"], chain["status"]) == ("parse", "error")  # the parser itself is not a span


def test_a_tool_error_the_agent_handles_marks_the_tool(transport: FakeTransport) -> None:
    @tool
    def refund() -> str:
        """Refund an order."""
        raise ToolException("no such order")

    refund.handle_tool_error = True
    graph = agent(ScriptedModel(answers=[use("refund"), "Sorry."]), tools=[refund])
    graph.invoke({"messages": "Refund me"}, handler())

    spans = by_name(transport)
    assert (spans["refund"]["status"], spans["refund"]["errorMessage"]) == ("error", "no such order")
    assert (spans["tools"]["status"], spans["support"]["status"]) == ("ok", "ok")


def test_waiting_for_a_person_is_not_a_failure(transport: FakeTransport) -> None:
    class State(TypedDict):
        approved: bool

    def approve(state: State) -> State:
        return {"approved": interrupt("Refund 120 EUR?")}

    graph = StateGraph(State)
    graph.add_node("approve", approve)
    graph.add_edge(START, "approve")
    graph.add_edge("approve", END)
    compiled = graph.compile(checkpointer=InMemorySaver(), name="refunds")
    compiled.invoke({"approved": False}, handler(configurable={"thread_id": "t-1"}))

    spans = by_name(transport)
    assert {span["status"] for span in spans.values()} == {"ok"}
    assert spans["approve"]["attributes"]["langgraph.interrupted"] is True


def test_a_completion_model_and_its_older_usage_format(transport: FakeTransport) -> None:
    FakeListLLM(responses=["Tomorrow."]).invoke("When?", handler())

    [call] = sent(transport)
    assert (call["name"], call["kind"], call["input"]) == ("text_completion", "llm", "When?")
    assert call["output"] == {"role": "assistant", "content": "Tomorrow."}


@pytest.fixture
def _hooks() -> Iterator[None]:
    before = list(langchain_hooks._configure_hooks)
    yield
    langchain_hooks._configure_hooks[:] = before
    pulse.langchain._instrumented.clear()


@pytest.mark.usefixtures("_hooks")
def test_instrument_records_every_run_once(transport: FakeTransport) -> None:
    pulse.langchain.instrument()
    pulse.langchain.instrument()

    ScriptedModel(answers=["Hi"]).invoke("Hello")
    ScriptedModel(answers=["Hi"]).invoke("Hello", handler())
    graph = agent(ScriptedModel(answers=[use("get_order", number=7), "It shipped."]))
    asyncio.run(graph.ainvoke({"messages": "Where is order 7?"}))

    assert [span["name"] for span in sent(transport)].count("chat gpt-4.1-mini") == 4
    assert tree(transport.spans)["query orders"] == "get_order"


def test_a_problem_in_pulse_never_reaches_the_chain(
    transport: FakeTransport, monkeypatch: pytest.MonkeyPatch, caplog: pytest.LogCaptureFixture
) -> None:
    def fail(*args: Any, **kwargs: Any) -> None:
        raise RuntimeError("bug")

    monkeypatch.setattr("pulse._client.tracer.start", fail)

    assert ScriptedModel(answers=["Hi"]).invoke("Hello", handler()).content == "Hi"
    assert "could not record a LangChain event (on_chat_model_start)" in caplog.text


def test_runs_that_never_end_are_forgotten(transport: FakeTransport, monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setattr("pulse.langchain._MAX_RUNS", 3)
    streams = [ScriptedModel(answers=["Hi there"]).stream("Hello", handler()) for _ in range(5)]
    for stream in streams:
        next(stream)

    assert len(pulse.langchain._runs) == 3
    for stream in streams:
        stream.close()  # type: ignore[attr-defined]
    assert len(sent(transport)) == 3
    assert not pulse.langchain._runs
