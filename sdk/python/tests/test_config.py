from __future__ import annotations

import pytest

from pulse._config import Config, from_environment, is_sendable_api_key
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


@pytest.mark.parametrize(
    "pasted",
    [
        "pk_abc_def\n",
        "  pk_abc_def\t",
        "\r\npk_abc_def\r\n",
        "﻿pk_abc_def",
        "\x1b[200~pk_abc_def\x1b[201~",
        "\x1b[200~pk_abc_def\x1b[201~\r\n",
    ],
)
def test_what_copy_and_paste_leaves_around_a_key_is_removed(pasted: str, monkeypatch: pytest.MonkeyPatch) -> None:
    assert Config(api_key=pasted).api_key == "pk_abc_def"

    monkeypatch.setenv("PULSE_API_KEY", pasted)
    assert from_environment().api_key == "pk_abc_def"


def test_a_key_of_only_whitespace_counts_as_no_key() -> None:
    assert Config(api_key=" \n").api_key is None
    assert Config(api_key="\x1b[200~\x1b[201~").api_key is None


@pytest.mark.parametrize("key", ["pk_abc def", "pk_abc\tdef", "pk_abc\x1bdef", "pk_abc\x00def", "pk_abcdéf"])
def test_keys_a_server_would_refuse_in_a_header_are_not_sendable(key: str) -> None:
    assert not is_sendable_api_key(key)


def test_printable_keys_are_sendable() -> None:
    assert is_sendable_api_key("pk_abcdefghij_klmnopqrstuvwxyz234567")


def test_ids_are_w3c_shaped_and_unique() -> None:
    traces = {new_trace_id() for _ in range(1000)}
    spans = {new_span_id() for _ in range(1000)}

    assert len(traces) == 1000
    assert len(spans) == 1000
    assert all(len(t) == 32 and t != "0" * 32 for t in traces)
    assert all(len(s) == 16 and s != "0" * 16 for s in spans)
