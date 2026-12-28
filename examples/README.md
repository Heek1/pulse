# Examples

| Example | Shows |
|---|---|
| [`simulator`](simulator) | A day of traffic from a support assistant: the live demo's data in your own Pulse |
| [`ai-sdk`](ai-sdk) | An agent on the Vercel AI SDK (TypeScript) |
| [`langgraph`](langgraph) | The same agent on LangGraph (Python) |

The two agents need a Pulse and one of its API keys, but no model provider's
key: a scripted model answers in the place of a real one. Start Pulse and create
a key as in the [quick start](../README.md#quick-start), then run one of them.
`PULSE_ENDPOINT` says where Pulse is, if not on `http://localhost:8080`.

## Vercel AI SDK

With Node.js 22.18 or later:

```bash
cd examples/ai-sdk
npm install
PULSE_API_KEY=pk_... node main.ts
```

## LangGraph

With Python 3.11 or later:

```bash
cd examples/langgraph
pip install pulse-llm langgraph
PULSE_API_KEY=pk_... python main.py
```

## What to look for

Open **Traces** in the dashboard: each run is one trace, `answer_ticket`.

- The agent's model calls, its tool, and under the tool the step the example
  records itself (`query orders`), all in one waterfall.
- The email address in the question arrived as `<email:…>`: Privacy Shield
  replaced it before it left the process.
- The trace belongs to user `user-42` and session `chat-7`, so it is also on the
  **Users** and **Sessions** pages.
- The AI SDK's example streams its answer, so its model calls show the time to
  the first token.

To use a real model, put yours in the place of the scripted one: `main.ts` and
`main.py` say where.
