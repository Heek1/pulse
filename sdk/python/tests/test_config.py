from __future__ import annotations

import pytest

from pulse._config import Config, from_environment
from pulse._ids import new_span_id, new_trace_id


def test_arguments_override_the_environment(monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setenv("PULSE_API_KEY", "pk_from_env")
    monkeypatch.setenv("PULSE_ENDPOINT", "https://env.example")
    monkeypatch.setenv("PULSE_SAMPLE_RATE", "0.25")
    monkeypatch.setenv("PULSE_CAPTURE_CONTENT", "false")

    config = from_environment(endpoint="https://arg.example")

    assert config.api_key == "pk_from_env"
    assert config.endpoint == "https://arg.example"
    assert config.sample_rate == 0.25
    assert config.capture_content is False
    assert config.spans_url == "https://arg.example/v1/spans"


@pytest.mark.parametrize(
    "settings",
    [
        {"sample_rate": 1.5},
        {"endpoint": "file:///etc/passwd"},
        {"max_batch_spans": 501},
        {"max_batch_spans": 100, "max_queue_spans": 10},
        {"flush_interval": 0},
        {"max_retries": -1},
    ],
)
def test_invalid_settings_are_rejected(settings: dict[str, object]) -> None:
    with pytest.raises(ValueError):  # noqa: PT011 - each case has its own message
        Config(**settings)  # type: ignore[arg-type]


def test_ids_are_w3c_shaped_and_unique() -> None:
    traces = {new_trace_id() for _ in range(1000)}
    spans = {new_span_id() for _ in range(1000)}

    assert len(traces) == 1000
    assert len(spans) == 1000
    assert all(len(t) == 32 and t != "0" * 32 for t in traces)
    assert all(len(s) == 16 and s != "0" * 16 for s in spans)
