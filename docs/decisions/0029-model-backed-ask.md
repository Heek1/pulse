# 0029. Ask Pulse reads questions with Claude when a key is set

- **Status:** accepted
- **Date:** 2026-12-07

## Context

Ask Pulse turns a question into a typed trace query (decision 0023). Its
rule-based parser in the dashboard handles common phrasings with no key, but
not every way of putting a question: "what did the checkout flow cost on
Monday", or a model named loosely. Decision 0023 left room for a model-backed
parser on the server, on two conditions: the model receives only the question
and what a query may say, never trace content, and its answer passes the same
validation as any other query.

## Decision

- **Optional, and off without a key.** `Pulse:Ask:AnthropicApiKey` turns it
  on. Without it `GET /v1/ask` answers `{ "model": null }`, the ask endpoint
  answers `404 ask_model_off`, and the dashboard reads questions with its own
  rules, as before. The static demo has no key.
- **Claude through the official SDK.** The API calls the Messages API with the
  Anthropic C# SDK (Apache-2.0), model `claude-opus-5-5` and effort `low` by
  default (`Pulse:Ask:Model`, `Pulse:Ask:Effort`): a question is a small task.
  The answer is constrained by structured output to a JSON schema of the query
  fields. With `Pulse:Ask:RefusalFallback` (on by default) a question the model
  declines is sent on to the API's default fallback model within the same
  request.
- **Only the question and model names leave Pulse.** The system prompt holds
  the query fields and the provider/model names Pulse has prices for, so a
  loosely named model maps to its id. The user turn is the question, marked off
  as data. Nothing is read from traces to build either, and a test checks the
  whole request body. The prompt holds no time and no user data, so it stays the
  same from one question to the next.
- **The answer is untrusted.** It passes `AskRules.Validate` in Pulse.Core: only
  known fields, each of the right type and within the traces API's limits.
  Unknown fields are errors, never ignored, and an invalid answer is not used
  (`502 ask_model_invalid`). The model may name the part of a question no field
  can express in `unsupported`, which the dashboard shows, as it shows the words
  the rules did not use. The dashboard's `web/lib/ask/query.ts` holds the same
  checks, so the query passes them again before it runs.
- **Limited per user and per instance.** Every question costs the key's owner,
  and anyone with a GitHub account may sign in when no allow-list is set. Each
  user may ask `Pulse:Ask:QuestionsPerMinute` (10) questions a minute and the
  whole instance `Pulse:Ask:InstanceQuestionsPerMinute` (120), with Redis token
  buckets shared by every API instance. A question takes at most
  `Pulse:Ask:TimeoutSeconds` (30), retry included.
- **The dashboard falls back.** When the model declines, fails, times out or is
  rate limited, the Ask page reads the question with its rules and says so. The
  ⌘K command bar stays rule-based: it reads as the user types, and a model call
  per keystroke would cost too much.
- **Nothing about a question is logged.** Failures log a reason (`timeout`,
  `not_json`, the exception's type); invalid answers log which fields were
  wrong. The question is the user's own text.

## Consequences

- With a key, the question leaves the instance for Anthropic's API. The
  threat model and the configuration docs say so; operators who must keep
  questions in-house leave the key unset.
- A model cannot widen what Ask Pulse can ask: its answer is a query of the
  same fields, run through the same parameterised query layer.
- The model's answer can still be wrong (a misread window, say). The chips show
  the query before it runs, and can be removed or edited.
