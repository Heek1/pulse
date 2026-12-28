"""``pulse.langchain`` against runs reported the way LangChain and LangGraph report them."""

from __future__ import annotations

import asyncio
from collections.abc import Iterator
from types import SimpleNamespace
from typing import Any
from uuid import uuid4

import pytest

import pulse

from . import langchain_fake as fake
from .conftest import FakeTransport, sent

if not fake.install():  # pragma: no cover - depends on the machine
    pytest.skip("LangChain is installed: see test_langchain_real.py", allow_module_level=True)

import pulse.langchain
from pulse.langchain import PulseCallbackHandler

HANDLER = PulseCallbackHandler()
PARSER: dict[str, Any] = {"tags": ("seq:step:3",), "run_type": "parser", "name": "StrOutputParser"}
MODEL: dict[str, Any] = {
    "metadata": {"ls_provider": "azure", "ls_model_name": "gpt-4.1-mini", "ls_model_type": "chat"},
    "invocation_params": {"model": "gpt-4.1-mini", "temperature": 0.2, "max_tokens": 500, "stop": None},
    "name": None,
}
ORDER = [{"name": "get_order", "args": {"number": 7}, "id": "call-1", "type": "tool_call"}]


def human(text: str) -> fake.BaseMessage:
    return fake.BaseMessage("human", text)


def ai(text: str, **fields: Any) -> fake.BaseMessage:
    about = {"model_name": "gpt-4.1-mini-2025-04-14", "finish_reason": "stop"}
    return fake.BaseMessage("ai", text, response_metadata=about, **fields)


def result(*messages: fake.BaseMessage) -> SimpleNamespace:
    """An ``LLMResult``."""
    return SimpleNamespace(
        generations=[[SimpleNamespace(message=message, text=message.content) for message in messages]], llm_output=None
    )


def call(answer: fake.BaseMessage, question: str = "Where is order 7?", tags: tuple[str, ...] = ()) -> None:
    with fake.run(HANDLER, "chat_model", [[human(question)]], tags=tags, **MODEL) as step:
        step.answer = result(answer)


def node(name: str, step: int, state: Any = None) -> Any:
    """A LangGraph node: a run named after it, tagged with the step it ran in."""
    metadata = {"langgraph_step": step, "langgraph_node": name}
    return fake.run(HANDLER, "chain", state or {}, name=name, tags=(f"graph:step:{step}",), metadata=metadata)


def tree(spans: list[dict[str, Any]]) -> dict[str, str | None]:
    """Each span's name with its parent's."""
    names = {span["spanId"]: span["name"] for span in spans}
    return {span["name"]: names.get(span.get("parentSpanId", "")) for span in spans}


def by_name(transport: FakeTransport) -> dict[str, dict[str, Any]]:
    return {span["name"]: span for span in sent(transport)}


def test_a_chain_is_a_trace_with_its_model_call_and_no_plumbing(transport: FakeTransport) -> None:
    usage = {
        "input_tokens": 1200,
        "output_tokens": 34,
        "input_token_details": {"cache_read": 1000, "cache_creation": 0, "ephemeral_1h_input_tokens": 100},
        "output_token_details": {"reasoning": 20},
    }
    metadata = {"session_id": "chat-1", "user_id": "user-7"}
    with fake.run(HANDLER, "chain", {"q": "Where?"}, name="answer", tags=("beta",), metadata=metadata) as root:
        with fake.run(HANDLER, "chain", {"q": "Where?"}, name="ChatPromptTemplate", run_type="prompt"):
            pass
        with fake.run(
            HANDLER, "chat_model", [[fake.BaseMessage("system", "Be brief."), human("Where?")]], **MODEL
        ) as c:
            c.answer = result(ai("It ships tomorrow.", usage_metadata=usage))
        with fake.run(HANDLER, "chain", ai("It ships tomorrow."), **PARSER):
            pass
        root.answer = "It ships tomorrow."

    spans = by_name(transport)
    assert tree(list(spans.values())) == {"answer": None, "chat gpt-4.1-mini": "answer"}
    answered, llm = spans["answer"], spans["chat gpt-4.1-mini"]
    assert answered["kind"] == "chain"
    assert answered["trace"] == {"name": "answer", "userRef": "user-7", "sessionRef": "chat-1", "tags": ["beta"]}
    assert (answered["input"], answered["output"]) == ({"q": "Where?"}, "It ships tomorrow.")
    assert llm["kind"] == "llm"
    assert (llm["provider"], llm["model"]) == ("openai", "gpt-4.1-mini-2025-04-14")
    assert (llm["inputTokens"], llm["outputTokens"]) == (1200, 34)
    assert llm["input"] == {
        "messages": [{"role": "system", "content": "Be brief."}, {"role": "user", "content": "Where?"}]
    }
    assert llm["output"] == {"role": "assistant", "content": "It ships tomorrow."}
    assert llm["attributes"] == {
        "gen_ai.request.temperature": 0.2,
        "gen_ai.request.max_tokens": 500,
        "gen_ai.response.finish_reasons": "stop",
        "gen_ai.usage.cache_read.input_tokens": 1000,
        "gen_ai.usage.cache_creation.input_tokens": 100,
        "pulse.usage.cache_creation.long_input_tokens": 100,
        "pulse.usage.reasoning_tokens": 20,
    }


def test_a_streamed_chain_gets_its_question_at_the_end_and_its_first_token_once(transport: FakeTransport) -> None:
    with fake.run(HANDLER, "chain", {"input": ""}, name="answer") as root:
        with fake.run(HANDLER, "chat_model", [[human("Where?")]], **MODEL) as step:
            HANDLER.on_llm_new_token("It", run_id=step.run_id)
            HANDLER.on_llm_new_token(" ships", run_id=step.run_id)
            step.answer = result(ai("It ships"))
        root.answer = "It ships"
        root.about = {"inputs": {"q": "Where?"}}

    spans = by_name(transport)
    assert spans["answer"]["input"] == {"q": "Where?"}
    attributes = spans["chat gpt-4.1-mini"]["attributes"]
    assert attributes["pulse.stream"] is True
    assert attributes["pulse.time_to_first_token_ms"] >= 0


def test_a_stream_nobody_reads_to_the_end_is_not_a_failure(transport: FakeTransport) -> None:
    def stream() -> Iterator[str]:
        with fake.run(HANDLER, "chat_model", [[human("Where?")]], **MODEL) as step:
            HANDLER.on_stream_event({}, run_id=step.run_id)
            step.about = {"response": result(ai("It sh"))}
            yield "It sh"

    chunks = stream()
    next(chunks)
    chunks.close()  # type: ignore[attr-defined]

    [llm] = sent(transport)
    assert llm["status"] == "ok"
    assert llm["output"]["content"] == "It sh"
    assert llm["attributes"]["pulse.stream.incomplete"] is True


def test_a_graph_is_an_agent_with_nodes_and_tools(transport: FakeTransport) -> None:
    inside = {"langgraph_step": 1, "langgraph_node": "model"}
    with fake.run(HANDLER, "chain", {"messages": [("user", "Where is order 7?")]}, name="support") as root:
        with node("model", 1):
            with fake.run(HANDLER, "chain", {}, name="call_model", tags=("seq:step:1",), metadata=inside):
                call(ai("", tool_calls=ORDER))
            with fake.run(HANDLER, "chain", {}, name="should_continue", tags=("seq:step:2",), metadata=inside):
                pass
        with node("tools", 2):
            described = {"name": "get_order", "description": "Find an order."}
            with fake.run(HANDLER, "tool", "{'number': 7}", serialized=described, inputs={"number": 7}) as used:
                with pulse.span("query orders", kind="retrieval"):
                    pass
                used.answer = fake.BaseMessage("tool", "Order 7 shipped", tool_call_id="call-1", status="success")
        root.answer = {"messages": [human("Where is order 7?"), ai("It shipped.")]}

    spans = by_name(transport)
    assert {name: (span["kind"], tree(list(spans.values()))[name]) for name, span in spans.items()} == {
        "support": ("agent", None),
        "model": ("chain", "support"),
        "chat gpt-4.1-mini": ("llm", "model"),
        "tools": ("chain", "support"),
        "get_order": ("tool", "tools"),
        "query orders": ("retrieval", "get_order"),
    }
    assert spans["support"]["input"] == {"messages": [{"role": "user", "content": "Where is order 7?"}]}
    assert spans["support"]["output"] == {"role": "assistant", "content": "It shipped."}
    assert (spans["get_order"]["input"], spans["get_order"]["output"]) == ({"number": 7}, "Order 7 shipped")
    asked = spans["chat gpt-4.1-mini"]["output"]["tool_calls"]
    assert asked == [{"id": "call-1", "name": "get_order", "arguments": {"number": 7}}]


def test_messages_keep_the_call_they_answer(transport: FakeTransport) -> None:
    history = [human("Where?"), ai("", tool_calls=ORDER), fake.BaseMessage("tool", "Shipped", tool_call_id="call-1")]
    with fake.run(HANDLER, "chat_model", [history], **MODEL) as step:
        step.answer = result(ai("One"), ai("Two"))
    with fake.run(HANDLER, "chain", {"messages": {"not": "messages"}}, name="odd"):
        pass

    llm, odd = sent(transport)
    assert llm["input"]["messages"][2] == {"role": "tool", "content": "Shipped", "tool_call_id": "call-1"}
    assert [answer["content"] for answer in llm["output"]] == ["One", "Two"]
    assert odd["input"] == {"messages": {"not": "messages"}}


def test_parallel_runs_do_not_mix(transport: FakeTransport) -> None:
    async def answer(name: str) -> None:
        with fake.run(HANDLER, "chain", "?", name=name):
            async with pulse.span(f"look up {name}"):
                await asyncio.sleep(0)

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
        call(ai("Hi"))

    spans = by_name(transport)
    assert tree(list(spans.values())) == {"ticket": None, "chat gpt-4.1-mini": "ticket"}
    assert "trace" not in spans["chat gpt-4.1-mini"]
    assert spans["chat gpt-4.1-mini"]["attributes"]["gen_ai.prompt.name"] == "support"


def test_content_is_masked(transport: FakeTransport) -> None:
    call(ai("Write to jane@example.com"), question="I am jane@example.com")

    [llm] = sent(transport)
    assert "jane@example.com" not in str(llm)
    assert llm["attributes"]["pulse.privacy.email"] == 2


def test_a_retriever_records_what_it_found(transport: FakeTransport) -> None:
    shelf = {"id": ["langchain", "retrievers", "Shelf"]}
    with fake.run(HANDLER, "retriever", "refunds", serialized=shelf) as step:
        step.answer = [SimpleNamespace(page_content="Refunds take 5 days.", metadata={"source": "faq.md"})]
    with pytest.raises(ConnectionError), fake.run(HANDLER, "retriever", "refunds"):
        raise ConnectionError("no database")

    found, failed = sent(transport)
    assert (found["name"], found["kind"], found["input"]) == ("Shelf", "retrieval", "refunds")
    assert found["output"] == [{"content": "Refunds take 5 days.", "metadata": {"source": "faq.md"}}]
    assert found["attributes"]["pulse.retrieval.documents"] == 1
    assert (failed["name"], failed["errorMessage"]) == ("retriever", "ConnectionError: no database")


def test_failures_are_recorded_where_they_happened(transport: FakeTransport) -> None:
    with pytest.raises(TimeoutError), fake.run(HANDLER, "chat_model", [[human("Hello")]], **MODEL):
        raise TimeoutError("too slow")
    with pytest.raises(ValueError, match="no such order"), fake.run(HANDLER, "tool", "7", name="get_order"):
        raise ValueError("no such order")
    with fake.run(HANDLER, "tool", "7", name="get_order") as handled:
        handled.answer = fake.BaseMessage("tool", "no such order", tool_call_id="call-1", status="error")
    with (
        pytest.raises(ValueError, match="not json"),
        fake.run(HANDLER, "chain", "Hello", name="parse"),
        fake.run(HANDLER, "chain", "Hello", **PARSER),
    ):
        raise ValueError("not json")

    spans = sent(transport)
    assert [(span["name"], span["errorMessage"]) for span in spans] == [
        ("chat gpt-4.1-mini", "TimeoutError: too slow"),
        ("get_order", "ValueError: no such order"),
        ("get_order", "no such order"),
        ("parse", "ValueError: not json"),  # the parser itself is not a span
    ]


def test_waiting_for_a_person_is_not_a_failure(transport: FakeTransport) -> None:
    class GraphBubbleUp(Exception):  # noqa: N818 - LangGraph's name
        pass

    class GraphInterrupt(GraphBubbleUp):
        pass

    with fake.run(HANDLER, "chain", {}, name="refunds"), pytest.raises(GraphInterrupt), node("approve", 1):
        raise GraphInterrupt("Refund 120 EUR?")

    spans = by_name(transport)
    assert {span["status"] for span in spans.values()} == {"ok"}
    assert spans["approve"]["attributes"]["langgraph.interrupted"] is True


def test_a_completion_model_and_its_older_usage_format(transport: FakeTransport) -> None:
    with fake.run(HANDLER, "llm", ["When?"], invocation_params={"model_name": "babbage-002"}) as step:
        step.answer = SimpleNamespace(
            generations=[[SimpleNamespace(text="Tomorrow.")]],
            llm_output={"token_usage": {"prompt_tokens": 3, "completion_tokens": 2}, "model_name": "babbage-002"},
        )

    [llm] = sent(transport)
    assert (llm["name"], llm["kind"], llm["input"]) == ("text_completion babbage-002", "llm", "When?")
    assert llm["output"] == {"role": "assistant", "content": "Tomorrow."}
    assert (llm["inputTokens"], llm["outputTokens"]) == (3, 2)


def test_instrument_registers_one_handler_for_every_thread() -> None:
    pulse.langchain.instrument()
    pulse.langchain.instrument()

    [(variable, inheritable, handler_class)] = fake.hooks
    assert isinstance(variable.get(), PulseCallbackHandler)
    assert inheritable
    assert handler_class is PulseCallbackHandler


def test_a_problem_in_pulse_never_reaches_the_chain(
    transport: FakeTransport, monkeypatch: pytest.MonkeyPatch, caplog: pytest.LogCaptureFixture
) -> None:
    def fail(*args: Any, **kwargs: Any) -> None:
        raise RuntimeError("bug")

    monkeypatch.setattr("pulse._client.tracer.start", fail)

    call(ai("Hi"))

    assert "could not record a LangChain event (on_chat_model_start)" in caplog.text


def test_runs_that_never_end_are_forgotten(transport: FakeTransport, monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setattr("pulse.langchain._MAX_RUNS", 3)
    started = [uuid4() for _ in range(5)]
    for run_id in started:
        HANDLER.on_tool_start(None, "7", run_id=run_id, name="get_order")

    assert len(pulse.langchain._runs) == 3
    for run_id in started:
        HANDLER.on_tool_end("done", run_id=run_id)
    assert len(sent(transport)) == 3
    assert not pulse.langchain._runs


@pytest.mark.parametrize(
    ("provider", "asked", "answered", "expected"),
    [
        ("openrouter", "openai/gpt-5", "openai/gpt-5-2026-08-07", ("openai", "gpt-5-2026-08-07")),
        ("openrouter", "mistralai/mistral-large", "mistralai/mistral-large", ("mistral", "mistral-large")),
        ("openrouter", "openai/gpt-5", "gpt-5", ("openai", "gpt-5")),
        ("huggingface", "meta-llama/Llama-4", "meta-llama/Llama-4", ("huggingface", "meta-llama/Llama-4")),
        ("google_genai", "models/gemini-3-pro", "gemini-3-pro", ("google", "gemini-3-pro")),
    ],
)
def test_a_model_belongs_to_its_maker_whoever_sells_it(
    transport: FakeTransport, provider: str, asked: str, answered: str, expected: tuple[str, str]
) -> None:
    metadata = {"ls_provider": provider, "ls_model_name": asked}
    with fake.run(HANDLER, "chat_model", [[human("Hi")]], metadata=metadata) as call:
        call.answer = result(fake.BaseMessage("ai", "Hello", response_metadata={"model_name": answered}))

    span = sent(transport)[0]
    assert (span["provider"], span["model"]) == expected


@pytest.mark.parametrize(
    ("said", "recorded"),
    [
        ('{"number": 7, "state": "shipped"}', {"number": 7, "state": "shipped"}),
        ("[1, 2", "[1, 2"),
        ("Order 7 shipped", "Order 7 shipped"),
    ],
)
def test_a_tools_json_is_recorded_as_what_it_says(transport: FakeTransport, said: str, recorded: object) -> None:
    with fake.run(HANDLER, "tool", "7", name="get_order") as used:
        used.answer = fake.BaseMessage("tool", said, tool_call_id="call-1", status="success")

    assert sent(transport)[0]["output"] == recorded
