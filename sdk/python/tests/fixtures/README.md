# Provider response fixtures

Response bodies in each provider's documented format, used to test `pulse.wrap()`
without network access or API keys. Values are invented; no real conversation or
account data is stored here.

- `openai_*`: OpenAI Chat Completions, Responses and Embeddings objects; `.jsonl`
  files hold one streamed chunk or event per line.
- `anthropic_*`: Anthropic Messages objects and the server-sent event sequence of
  a streamed message.
- `gemini_*`: Google Gen AI `GenerateContentResponse` objects, using the field
  names the Python SDK exposes (snake_case).

When a provider changes its format, update the fixture from the provider's API
reference, and keep the old one while older SDK versions still produce it.
