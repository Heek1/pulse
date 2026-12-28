"""A support agent on LangGraph, recorded by Pulse.

PULSE_API_KEY=pk_... python main.py "Where is order 1042?"
"""

import sys

import pulse
import pulse.langchain
from langchain_core.messages import SystemMessage
from langchain_core.tools import tool
from langgraph.graph import START, MessagesState, StateGraph
from langgraph.prebuilt import ToolNode, tools_condition
from model import ScriptedModel

pulse.init()  # reads PULSE_API_KEY, and PULSE_ENDPOINT if Pulse is not on localhost:8080
pulse.langchain.instrument()


@tool
def get_order(number: int) -> dict[str, object]:
    """Find an order by its number."""
    # Your own steps inside a tool are recorded under it.
    with pulse.span("query orders", kind="retrieval"):
        return {"number": number, "state": "shipped", "arrives": "tomorrow"}


# Yours goes here, for example ChatOpenAI(model="gpt-5-mini") from langchain-openai.
model = ScriptedModel().bind_tools([get_order])


def assistant(state: MessagesState) -> dict[str, object]:
    system = SystemMessage("You answer questions about orders in one sentence.")
    return {"messages": [model.invoke([system, *state["messages"]])]}


graph = (
    StateGraph(MessagesState)
    .add_node("assistant", assistant)
    .add_node("tools", ToolNode([get_order]))
    .add_edge(START, "assistant")
    .add_conditional_edges("assistant", tools_condition)
    .add_edge("tools", "assistant")
    .compile()
)

question = sys.argv[1] if len(sys.argv) > 1 else "Where is order 1042? Write to jane@example.com"
state = graph.invoke(
    {"messages": [{"role": "user", "content": question}]},
    {"run_name": "answer_ticket", "metadata": {"user_id": "user-42", "session_id": "chat-7"}},
)
print(state["messages"][-1].content)
pulse.shutdown()  # sends what is still queued
