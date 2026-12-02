"""
Privacy Shield: masks personal data and secrets in captured content before it leaves the app.

Each detected value is replaced by a placeholder such as ``<email:kfbnoaedlh>``. The
letters are an HMAC of the value under a key known only to the application, so the
same value always gets the same placeholder (traces stay debuggable: "these two calls
were about the same customer") while the original cannot be recovered or brute-forced
by anyone who only sees the traces. Placeholders contain no digits, so no detector
ever matches a placeholder again.
"""

from __future__ import annotations

import functools
import hashlib
import hmac
import logging
import os
import re
from collections.abc import Callable, Iterable, Mapping, MutableMapping
from dataclasses import dataclass, field
from typing import Any

logger = logging.getLogger("pulse")

KINDS: tuple[str, ...] = ("secret", "jwt", "email", "iban", "card", "phone")
"""Built-in detectors, in the order they run: secrets first, because they contain digits and ``@``."""

_KIND_NAME = re.compile(r"^[a-z][a-z0-9_]{0,31}$")
_PLACEHOLDER_LETTERS = "abcdefghijklmnop"  # one letter per hex digit: placeholders never contain digits
_PLACEHOLDER_LENGTH = 10  # 40 bits: collisions are unlikely below about a million distinct values
_MIN_LENGTH = 6  # nothing shorter can contain a detectable value
_KEY_CONTEXT = b"pulse-privacy-shield-v1\x00"

_SECRET = re.compile(
    r"-----BEGIN [A-Z ]*PRIVATE KEY-----[\s\S]{1,8192}?-----END [A-Z ]*PRIVATE KEY-----"
    r"|(?<![A-Za-z0-9_-])(?:"
    r"sk-(?:ant-|proj-|svcacct-|admin-)?[A-Za-z0-9_-]{20,}"  # OpenAI, Anthropic
    r"|(?:sk|rk)_(?:live|test)_[A-Za-z0-9]{16,}"  # Stripe secret and restricted keys
    r"|pk_[a-z2-7]{10}_[a-z2-7]{52}"  # Pulse ingest keys
    r"|(?:AKIA|ASIA)[0-9A-Z]{16}"  # AWS access key ids
    r"|gh[pousr]_[A-Za-z0-9]{36,}|github_pat_[A-Za-z0-9_]{40,}"  # GitHub
    r"|glpat-[A-Za-z0-9_-]{20,}"  # GitLab
    r"|xox[abposr]-[A-Za-z0-9-]{10,}"  # Slack
    r"|AIza[0-9A-Za-z_-]{35}"  # Google API keys
    r")(?![A-Za-z0-9_-])"
)
_JWT = re.compile(r"(?<![A-Za-z0-9_-])eyJ[A-Za-z0-9_-]{8,}\.eyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}")
_EMAIL = re.compile(
    r"(?<![A-Za-z0-9._%+-])[A-Za-z0-9._%+-]{1,64}@(?:[A-Za-z0-9-]{1,63}\.)+[A-Za-z]{2,24}(?![A-Za-z0-9-])"
)
_IBAN = re.compile(r"(?<![A-Za-z0-9])[A-Z]{2}\d{2}(?: ?[A-Z0-9]{4}){2,7}(?: ?[A-Z0-9]{1,4})?(?![A-Za-z0-9])")
_CARD = re.compile(r"(?<![\d.-])\d(?:[ -]?\d){12,18}(?![\d])")
_PHONE = re.compile(
    r"(?<![\w+])(?:\+|00)[1-9]\d{0,2}(?:[ .-]?\(?\d{1,4}\)?){2,5}(?![\d])"  # international
    r"|(?<!\w)\(\d{3}\) ?\d{3}[ .-]\d{4}(?!\d)"  # (555) 123-4567
    r"|(?<![\w.-])\d{3}[ .-]\d{3}[ .-]\d{4}(?![\d.-])"  # 555-123-4567
)


@dataclass(frozen=True)
class PrivacyShield:
    """
    What to mask in captured content (prompts, outputs, error messages, attributes).

    - ``detect``: built-in detectors to use (default: all of ``KINDS``).
    - ``patterns``: extra regular expressions by name, e.g. ``{"order": r"ORD-\\d{6}"}``.
    - ``key``: HMAC key for placeholders. Set it (or ``PULSE_PRIVACY_KEY``) to keep
      placeholders stable when the API key is rotated; by default it is derived from
      the API key, which Pulse itself never stores.
    - ``redact``: a function applied to every captured string after masking, for
      anything patterns cannot express. If it raises, the string is dropped.
    """

    detect: Iterable[str] = KINDS
    patterns: Mapping[str, str | re.Pattern[str]] = field(default_factory=dict)
    key: str | bytes | None = None
    redact: Callable[[str], str] | None = None

    def __post_init__(self) -> None:
        unknown = set(self.detect) - set(KINDS)
        if unknown:
            raise ValueError(f"unknown detectors {sorted(unknown)}; choose from {list(KINDS)}")
        for name in self.patterns:
            if not _KIND_NAME.match(name):
                raise ValueError(f"pattern name {name!r} must be lowercase letters, digits or _ (max 32)")


@dataclass(frozen=True, slots=True)
class _Detector:
    kind: str
    pattern: re.Pattern[str]
    hint: str | None  # a substring every match contains: skips the regex for most strings
    valid: Callable[[str], bool]
    normalise: Callable[[str], str]


def _always(_: str) -> bool:
    return True


def _same(value: str) -> str:
    return value


def _digits(value: str) -> str:
    return "".join(character for character in value if character.isdigit())


def luhn(number: str) -> bool:
    """Whether a digit string passes the Luhn checksum used by payment cards."""
    total = 0
    for position, character in enumerate(reversed(number)):
        digit = int(character)
        if position % 2 == 1:
            digit = digit * 2 - 9 if digit > 4 else digit * 2
        total += digit
    return total % 10 == 0


def _card(value: str) -> bool:
    # Issuer ranges start with 2-6; this keeps millisecond timestamps and ids from looking like cards.
    digits = _digits(value)
    return 13 <= len(digits) <= 19 and digits[0] in "23456" and len(set(digits)) > 1 and luhn(digits)


def _secret(value: str) -> bool:
    # Real keys are random and contain digits; "sk-learn-compatible-..." is prose.
    return "PRIVATE KEY" in value or any(character.isdigit() for character in value)


def _iban_normal(value: str) -> str:
    return value.replace(" ", "").upper()


def _iban(value: str) -> bool:
    """ISO 13616 check: move the first four characters to the end, letters to numbers, mod 97 == 1."""
    compact = _iban_normal(value)
    if not 15 <= len(compact) <= 34:
        return False
    rearranged = compact[4:] + compact[:4]
    return int("".join(str(int(character, 36)) for character in rearranged)) % 97 == 1


def _phone(value: str) -> bool:
    return 7 <= len(_digits(value)) <= 15


def _phone_normal(value: str) -> str:
    digits = _digits(value)
    return digits[2:] if value.lstrip().startswith("00") else digits


_BUILT_IN = {
    "secret": _Detector("secret", _SECRET, None, _secret, _same),
    "jwt": _Detector("jwt", _JWT, "eyJ", _always, _same),
    "email": _Detector("email", _EMAIL, "@", _always, str.lower),
    "iban": _Detector("iban", _IBAN, None, _iban, _iban_normal),
    "card": _Detector("card", _CARD, None, _card, _digits),
    "phone": _Detector("phone", _PHONE, None, _phone, _phone_normal),
}


class Masker:
    """A compiled ``PrivacyShield`` with its key; masks strings and counts what it masked."""

    def __init__(self, shield: PrivacyShield, *, key: str | bytes | None, api_key: str | None) -> None:
        self._key = _key_material(shield.key or key, api_key)
        self._redact = shield.redact
        selected = set(shield.detect)
        self._detectors = [_BUILT_IN[kind] for kind in KINDS if kind in selected]
        for name, pattern in shield.patterns.items():
            compiled = pattern if isinstance(pattern, re.Pattern) else re.compile(pattern)
            self._detectors.append(_Detector(name, compiled, None, _always, _same))

    def mask(self, text: str, counts: MutableMapping[str, Any]) -> str:
        """``text`` with every detected value replaced; ``counts["pulse.privacy.<kind>"]`` is incremented."""
        if len(text) >= _MIN_LENGTH:
            for detector in self._detectors:
                if detector.hint is None or detector.hint in text:
                    replace = functools.partial(self._replace, detector=detector, counts=counts)
                    text = detector.pattern.sub(replace, text)
        if self._redact is None:
            return text
        try:
            return self._redact(text)
        except Exception:
            logger.exception("pulse: the redact hook failed; the string is dropped")
            counts["pulse.privacy.redact_failed"] = counts.get("pulse.privacy.redact_failed", 0) + 1
            return "<redact failed>"

    def mask_tree(self, value: Any, counts: MutableMapping[str, Any]) -> Any:
        """Masks every string in a JSON-safe value (keys are left alone)."""
        if isinstance(value, str):
            return self.mask(value, counts)
        if isinstance(value, dict):
            return {key: self.mask_tree(item, counts) for key, item in value.items()}
        if isinstance(value, list):
            return [self.mask_tree(item, counts) for item in value]
        return value

    def placeholder(self, kind: str, value: str) -> str:
        digest = hmac.new(self._key, f"{kind}\x00{value}".encode(), hashlib.sha256).hexdigest()
        letters = "".join(_PLACEHOLDER_LETTERS[int(character, 16)] for character in digest[:_PLACEHOLDER_LENGTH])
        return f"<{kind}:{letters}>"

    def _replace(self, match: re.Match[str], detector: _Detector, counts: MutableMapping[str, Any]) -> str:
        value = match.group(0)
        if not detector.valid(value):
            return value
        name = f"pulse.privacy.{detector.kind}"
        counts[name] = counts.get(name, 0) + 1
        return self.placeholder(detector.kind, detector.normalise(value))


def _key_material(explicit: str | bytes | None, api_key: str | None) -> bytes:
    if explicit:
        return explicit.encode() if isinstance(explicit, str) else explicit
    if api_key:
        # A subkey, never the API key itself: placeholders must not help anyone guess it. The API
        # key is random (260 bits), so one PRF call is the right derivation (NIST SP 800-108);
        # a slow password hash would only delay start-up.
        return hmac.new(api_key.encode(), _KEY_CONTEXT, hashlib.sha256).digest()
    return os.urandom(32)  # nothing is sent without an API key; stable within the process


def build(privacy: bool | PrivacyShield, *, key: str | None, api_key: str | None) -> Masker | None:
    """The masker for a configuration, or ``None`` when Privacy Shield is off."""
    if privacy is False:
        return None
    shield = privacy if isinstance(privacy, PrivacyShield) else PrivacyShield()
    return Masker(shield, key=key, api_key=api_key)
