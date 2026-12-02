from __future__ import annotations

import base64
import json
import re
from typing import Any

import pytest

import pulse
from pulse import PrivacyShield
from pulse._privacy import KINDS, Masker, luhn

from .conftest import FakeTransport, sent
from .fakes import OpenAI, load

PLACEHOLDER = re.compile(r"^<([a-z_]+):([a-p]{10})>$")


def masker(**shield: Any) -> Masker:
    return Masker(PrivacyShield(**shield), key="test-key", api_key=None)


def mask(text: str, **shield: Any) -> tuple[str, dict[str, Any]]:
    counts: dict[str, Any] = {}
    return masker(**shield).mask(text, counts), counts


# Secrets are assembled at runtime so that secret scanners do not flag this file.
def _b64(document: dict[str, Any]) -> str:
    return base64.urlsafe_b64encode(json.dumps(document).encode()).decode().rstrip("=")


JWT = f"{_b64({'alg': 'HS256', 'typ': 'JWT'})}.{_b64({'sub': '42'})}.{'s1gnature_' + 'Ab3' * 5}"
OPENAI_KEY = "sk-" + "proj-" + "Ab1" * 15
AWS_KEY = "AK" + "IA" + "Z7" * 8
GITHUB_TOKEN = "gh" + "p_" + "a1B2" * 9
PULSE_KEY = "pk_" + "abcdefghij" + "_" + "a2b3" * 13
PEM = "-----BEGIN " + "PRIVATE KEY-----\nMIIEvQIBADANBgkqhkiG9w0BAQEFAASC\n-----END " + "PRIVATE KEY-----"


@pytest.mark.parametrize(
    ("kind", "value"),
    [
        ("email", "Jane.Doe@Example.com"),
        ("phone", "+380 67 123 4567"),
        ("phone", "+1 (555) 123-4567"),
        ("phone", "(555) 123-4567"),
        ("phone", "555.123.4567"),
        ("phone", "0044 20 7946 0958"),
        ("card", "4111 1111 1111 1111"),
        ("card", "5555-5555-5555-4444"),
        ("card", "3782 822463 10005"),
        ("iban", "DE89 3704 0044 0532 0130 00"),
        ("iban", "GB82WEST12345698765432"),
        ("secret", OPENAI_KEY),
        ("secret", AWS_KEY),
        ("secret", GITHUB_TOKEN),
        ("secret", PULSE_KEY),
        ("secret", PEM),
        ("jwt", JWT),
    ],
)
def test_each_detector_replaces_the_value_with_a_placeholder(kind: str, value: str) -> None:
    masked, counts = mask(f"before {value} after")

    placeholder = masked.removeprefix("before ").removesuffix(" after")
    match = PLACEHOLDER.match(placeholder)
    assert match is not None, masked
    assert match.group(1) == kind
    assert counts == {f"pulse.privacy.{kind}": 1}


@pytest.mark.parametrize(
    "text",
    [
        "on 2026-12-03 at 12:30, see v1.2.3",
        "server 192.168.1.100 answered",
        "order 12345, invoice 2026-0001",
        "timestamp 1764633600000",  # 13 digits, but not an issuer range
        "card 4111 1111 1111 1112",  # fails the Luhn check
        "id 12345678901234567890",  # too long for a card
        "use sk-learn-compatible-transformers",  # looks like a key prefix, but it is prose
        "growth +15% this quarter",
        "short",
    ],
)
def test_ordinary_text_is_left_alone(text: str) -> None:
    assert mask(text) == (text, {})


def test_an_iban_with_a_wrong_checksum_is_not_reported_as_an_iban() -> None:
    masked, counts = mask("DE88 3704 0044 0532 0130 00")
    assert "pulse.privacy.iban" not in counts
    assert masked.startswith("DE88")


def test_placeholders_are_deterministic_and_normalised() -> None:
    shield = masker()

    def one(text: str) -> str:
        return shield.mask(text, {})

    assert one("jane.doe@example.com") == one("JANE.DOE@EXAMPLE.COM")
    assert one("+1 (555) 123-4567") == one("+1 555 123 4567")
    assert one("4111 1111 1111 1111") == one("4111-1111-1111-1111")
    assert one("DE89 3704 0044 0532 0130 00") == one("DE89370400440532013000")
    assert one("jane.doe@example.com") != one("john.doe@example.com")


def test_placeholders_depend_on_the_key() -> None:
    first = Masker(PrivacyShield(), key="project-one", api_key=None).mask("jane@example.com", {})
    second = Masker(PrivacyShield(), key="project-two", api_key=None).mask("jane@example.com", {})
    from_api_key = Masker(PrivacyShield(), key=None, api_key=PULSE_KEY).mask("jane@example.com", {})
    explicit = Masker(PrivacyShield(key="project-one"), key="ignored", api_key=PULSE_KEY).mask("jane@example.com", {})

    assert first != second
    assert from_api_key not in {first, second}
    assert explicit == first


def test_detectors_can_be_chosen_and_patterns_added() -> None:
    masked, counts = mask(
        "jane@example.com ordered ORD-123456 with card 4111 1111 1111 1111",
        detect=["card"],
        patterns={"order": r"ORD-\d{6}"},
    )

    assert masked.startswith("jane@example.com ordered <order:")
    assert counts == {"pulse.privacy.card": 1, "pulse.privacy.order": 1}


def test_invalid_shield_settings_are_rejected() -> None:
    with pytest.raises(ValueError, match="unknown detectors"):
        PrivacyShield(detect=["email", "ssn"])
    with pytest.raises(ValueError, match="pattern name"):
        PrivacyShield(patterns={"Order ID": r"\d+"})
    assert set(KINDS) == {"secret", "jwt", "email", "iban", "card", "phone"}


def test_the_redact_hook_runs_after_masking_and_fails_closed() -> None:
    masked, _ = mask("Dear Jane Doe, jane@example.com", redact=lambda text: text.replace("Jane Doe", "<name>"))
    assert masked.startswith("Dear <name>, <email:")

    def broken(text: str) -> str:
        raise RuntimeError("bug in the hook")

    masked, counts = mask("Dear Jane Doe", redact=broken)
    assert masked == "<redact failed>"
    assert counts == {"pulse.privacy.redact_failed": 1}


def test_luhn() -> None:
    assert luhn("79927398713")
    assert not luhn("79927398710")


# -- what leaves the process ----------------------------------------------------------------------


def test_captured_content_errors_attributes_and_trace_fields_are_masked(transport: FakeTransport) -> None:
    with (
        pulse.trace("support", user_ref="jane@example.com", metadata={"contact": "+1 (555) 123-4567"}),
        pulse.span("lookup", kind="tool") as span,
    ):
        span.set_input({"query": "refund for jane@example.com", "card": "4111 1111 1111 1111"})
        span.set_output(["sent to jane@example.com"])
        span.set_attribute("requested_by", "jane@example.com")
        span.record_error(ValueError("no account for jane@example.com"))

    spans = {span["name"]: span for span in sent(transport)}
    wire = json.dumps(spans)
    assert "jane@example.com" not in wire
    assert "4111 1111" not in wire
    assert "123-4567" not in wire  # random trace ids may contain any short digit run

    lookup = spans["lookup"]
    email = lookup["output"][0].removeprefix("sent to ")
    assert lookup["input"]["query"] == f"refund for {email}"
    assert lookup["attributes"]["requested_by"] == email
    assert lookup["errorMessage"] == f"ValueError: no account for {email}"
    assert lookup["attributes"]["pulse.privacy.email"] == 4
    assert lookup["attributes"]["pulse.privacy.card"] == 1
    root = spans["support"]["trace"]
    assert root["userRef"] == email  # the same customer keeps the same placeholder
    assert PLACEHOLDER.match(root["metadata"]["contact"])


def test_wrapped_clients_send_the_real_request_but_record_a_masked_one(transport: FakeTransport) -> None:
    raw = OpenAI(lambda *_: load("openai_chat.json"))
    messages = [{"role": "user", "content": f"My key is {OPENAI_KEY}, email jane@example.com"}]

    pulse.wrap(raw).chat.completions.create(model="gpt-4.1-mini", messages=messages)

    assert raw.requests[0][1]["messages"][0]["content"] == messages[0]["content"]  # the provider sees the original
    (span,) = sent(transport)
    recorded = span["input"]["messages"][0]["content"]
    assert OPENAI_KEY not in recorded
    assert "jane@example.com" not in recorded
    assert span["attributes"]["pulse.privacy.secret"] == 1


def test_previews_of_large_content_are_masked_even_when_masking_shortens_the_text(transport: FakeTransport) -> None:
    # Two private keys fill the first 16 KiB window exactly, so the window ends inside the
    # email; masking shrinks the window to a few characters, which would pull the cut-off
    # fragment into the preview if the window did not grow.
    body = "A" * 8136
    pem = "-----BEGIN " + "PRIVATE KEY-----" + body + "-----END " + "PRIVATE KEY-----"
    text = f"{pem} {pem} jane.doe@example.com " + "w" * 20_000

    with pulse.span("big", kind="llm") as span:
        span.set_input(text)

    (wire,) = sent(transport)
    preview = wire["input"]["preview"]
    assert wire["input"]["pulseTruncated"] is True
    assert "jane" not in preview
    assert preview.count("<secret:") == 2
    assert "<email:" in preview
    assert wire["attributes"]["pulse.privacy.email"] == 1


def test_privacy_can_be_turned_off() -> None:
    fake = FakeTransport()
    pulse.init(api_key="pk_test", transport=fake, privacy=False, flush_interval=0.05)
    try:
        with pulse.span("raw", kind="tool") as span:
            span.set_input("jane@example.com")
        (wire,) = sent(fake)
    finally:
        pulse.init(enabled=False)

    assert wire["input"] == "jane@example.com"
    assert "attributes" not in wire


def test_privacy_settings_come_from_the_environment(monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setenv("PULSE_PRIVACY", "false")
    assert pulse.init(api_key="pk_test", transport=FakeTransport()).config.privacy is False
    monkeypatch.setenv("PULSE_PRIVACY", "true")
    monkeypatch.setenv("PULSE_PRIVACY_KEY", "stable-key")
    try:
        config = pulse.init(api_key="pk_test", transport=FakeTransport()).config
    finally:
        pulse.init(enabled=False)
    assert config.privacy is True
    assert config.privacy_key == "stable-key"
