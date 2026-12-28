"""Strict JSON subset for the BlenderMind Alpha wire contract (v1).

Mirrors Assets/Alpha/Contract/StrictJson.cs: no comments, no duplicate keys,
no non-finite numbers, no leading zeros, no trailing content; bounded input
size, nesting depth, object keys, array items and string length.
"""

from __future__ import annotations

import math

MAX_INPUT_CHARS = 65536
MAX_DEPTH = 32
MAX_OBJECT_KEYS = 64
MAX_ARRAY_ITEMS = 64
MAX_STRING_CHARS = 4096


class ErrorCode:
    """Stable error code names; identical to the C# ErrorCode enum names."""

    MalformedJson = "MalformedJson"
    DuplicateKey = "DuplicateKey"
    NonFiniteNumber = "NonFiniteNumber"
    TooLarge = "TooLarge"
    TooDeep = "TooDeep"
    UnknownVersion = "UnknownVersion"
    UnknownType = "UnknownType"
    UnknownField = "UnknownField"
    MissingField = "MissingField"
    WrongType = "WrongType"
    BadValue = "BadValue"
    BindingMismatch = "BindingMismatch"
    # Present in the C# enum; not produced by the JSON/message parser.
    StaleSession = "StaleSession"
    StaleGeneration = "StaleGeneration"
    StaleWindow = "StaleWindow"
    DeadlineExpired = "DeadlineExpired"
    ProtocolConflict = "ProtocolConflict"
    InvalidState = "InvalidState"
    ReconcileConflict = "ReconcileConflict"
    NoPendingAck = "NoPendingAck"

    ALL = (
        "MalformedJson", "DuplicateKey", "NonFiniteNumber", "TooLarge", "TooDeep",
        "UnknownVersion", "UnknownType", "UnknownField", "MissingField", "WrongType",
        "BadValue", "BindingMismatch", "StaleSession", "StaleGeneration", "StaleWindow",
        "DeadlineExpired", "ProtocolConflict", "InvalidState", "ReconcileConflict",
        "NoPendingAck",
    )


class ContractError(Exception):
    """A contract violation with a stable error code (name of the C# enum value)."""

    def __init__(self, code: str, detail: str = ""):
        super().__init__(f"{code}: {detail}" if detail else code)
        self.code = code
        self.detail = detail


class JsonNumber:
    """A parsed JSON number: double value, integer-ness (no fraction/exponent) and raw text."""

    __slots__ = ("value", "is_integer", "raw")

    def __init__(self, value: float, is_integer: bool, raw: str):
        self.value = value
        self.is_integer = is_integer
        self.raw = raw

    def __repr__(self) -> str:  # pragma: no cover - debugging aid
        return f"JsonNumber({self.raw})"


def utf16_len(text: str) -> int:
    """Length in UTF-16 code units, matching .NET string.Length."""
    return len(text) + sum(1 for ch in text if ord(ch) > 0xFFFF)


def _is_digit(ch: str) -> bool:
    return "0" <= ch <= "9"


def _hex_value(ch: str) -> int:
    if "0" <= ch <= "9":
        return ord(ch) - ord("0")
    if "a" <= ch <= "f":
        return ord(ch) - ord("a") + 10
    if "A" <= ch <= "F":
        return ord(ch) - ord("A") + 10
    return -1


class _Parser:
    def __init__(self, text: str):
        self.text = text
        self.pos = 0
        self.depth = 0

    def error(self, code: str, detail: str) -> None:
        raise ContractError(code, detail)

    def parse_document(self):
        text = self.text
        if utf16_len(text) > MAX_INPUT_CHARS:
            self.error(ErrorCode.TooLarge, f"input exceeds {MAX_INPUT_CHARS} chars")
        if len(text) == 0:
            self.error(ErrorCode.MalformedJson, "empty input")
        self.skip_ws()
        value = self.parse_value()
        self.skip_ws()
        if self.pos != len(text):
            self.error(ErrorCode.MalformedJson, f"trailing content at {self.pos}")
        return value

    def skip_ws(self) -> None:
        text = self.text
        while self.pos < len(text) and text[self.pos] in " \t\n\r":
            self.pos += 1

    def parse_value(self):
        self.depth += 1
        if self.depth > MAX_DEPTH:
            self.error(ErrorCode.TooDeep, f"nesting exceeds {MAX_DEPTH}")
        try:
            if self.pos >= len(self.text):
                self.error(ErrorCode.MalformedJson, "unexpected end of input")
            c = self.text[self.pos]
            if c == "{":
                return self.parse_object()
            if c == "[":
                return self.parse_array()
            if c == '"':
                return self.parse_string()
            if c == "t":
                self.expect_literal("true")
                return True
            if c == "f":
                self.expect_literal("false")
                return False
            if c == "n":
                self.expect_literal("null")
                return None
            if c == "-" or _is_digit(c):
                return self.parse_number()
            self.error(ErrorCode.MalformedJson, f"unexpected char '{c}' at {self.pos}")
        finally:
            self.depth -= 1

    def expect_literal(self, literal: str) -> None:
        if self.text[self.pos:self.pos + len(literal)] != literal:
            self.error(ErrorCode.MalformedJson, f"invalid literal at {self.pos}")
        self.pos += len(literal)

    def parse_object(self):
        obj = {}
        text = self.text
        self.pos += 1
        self.skip_ws()
        if self.pos < len(text) and text[self.pos] == "}":
            self.pos += 1
            return obj
        while True:
            self.skip_ws()
            if self.pos >= len(text) or text[self.pos] != '"':
                self.error(ErrorCode.MalformedJson, f"expected object key at {self.pos}")
            key = self.parse_string()
            self.skip_ws()
            if self.pos >= len(text) or text[self.pos] != ":":
                self.error(ErrorCode.MalformedJson, f"expected ':' at {self.pos}")
            self.pos += 1
            self.skip_ws()
            value = self.parse_value()
            if key in obj:
                self.error(ErrorCode.DuplicateKey, f"duplicate key '{key}'")
            if len(obj) >= MAX_OBJECT_KEYS:
                self.error(ErrorCode.TooLarge, f"object exceeds {MAX_OBJECT_KEYS} keys")
            obj[key] = value
            self.skip_ws()
            if self.pos >= len(text):
                self.error(ErrorCode.MalformedJson, "unterminated object")
            c = text[self.pos]
            self.pos += 1
            if c == "}":
                return obj
            if c != ",":
                self.error(ErrorCode.MalformedJson, f"expected ',' or '}}' at {self.pos - 1}")

    def parse_array(self):
        arr = []
        text = self.text
        self.pos += 1
        self.skip_ws()
        if self.pos < len(text) and text[self.pos] == "]":
            self.pos += 1
            return arr
        while True:
            self.skip_ws()
            value = self.parse_value()
            if len(arr) >= MAX_ARRAY_ITEMS:
                self.error(ErrorCode.TooLarge, f"array exceeds {MAX_ARRAY_ITEMS} items")
            arr.append(value)
            self.skip_ws()
            if self.pos >= len(text):
                self.error(ErrorCode.MalformedJson, "unterminated array")
            c = text[self.pos]
            self.pos += 1
            if c == "]":
                return arr
            if c != ",":
                self.error(ErrorCode.MalformedJson, f"expected ',' or ']' at {self.pos - 1}")

    def parse_string(self) -> str:
        text = self.text
        self.pos += 1
        chars = []
        units = 0
        while True:
            if self.pos >= len(text):
                self.error(ErrorCode.MalformedJson, "unterminated string")
            c = text[self.pos]
            self.pos += 1
            if c == '"':
                break
            if ord(c) < 0x20:
                self.error(ErrorCode.MalformedJson, "control character in string")
            if c == "\\":
                if self.pos >= len(text):
                    self.error(ErrorCode.MalformedJson, "unterminated escape")
                e = text[self.pos]
                self.pos += 1
                if e == '"':
                    ch = '"'
                elif e == "\\":
                    ch = "\\"
                elif e == "/":
                    ch = "/"
                elif e == "b":
                    ch = "\b"
                elif e == "f":
                    ch = "\f"
                elif e == "n":
                    ch = "\n"
                elif e == "r":
                    ch = "\r"
                elif e == "t":
                    ch = "\t"
                elif e == "u":
                    if self.pos + 4 > len(text):
                        self.error(ErrorCode.MalformedJson, "short unicode escape")
                    code = 0
                    for i in range(4):
                        h = _hex_value(text[self.pos + i])
                        if h < 0:
                            self.error(ErrorCode.MalformedJson, "bad unicode escape")
                        code = (code << 4) | h
                    self.pos += 4
                    ch = chr(code)
                else:
                    self.error(ErrorCode.MalformedJson, f"invalid escape '\\{e}'")
                chars.append(ch)
                units += 1
            else:
                chars.append(c)
                units += 2 if ord(c) > 0xFFFF else 1
            if units > MAX_STRING_CHARS:
                self.error(ErrorCode.TooLarge, f"string exceeds {MAX_STRING_CHARS} chars")
        return "".join(chars)

    def parse_number(self) -> JsonNumber:
        text = self.text
        start = self.pos
        if text[self.pos] == "-":
            self.pos += 1
        if self.pos >= len(text):
            self.error(ErrorCode.MalformedJson, "bad number")
        if text[self.pos] == "0":
            self.pos += 1
            if self.pos < len(text) and _is_digit(text[self.pos]):
                self.error(ErrorCode.MalformedJson, "leading zero in number")
        elif "1" <= text[self.pos] <= "9":
            while self.pos < len(text) and _is_digit(text[self.pos]):
                self.pos += 1
        else:
            self.error(ErrorCode.MalformedJson, f"bad number at {self.pos}")

        is_integer = True
        if self.pos < len(text) and text[self.pos] == ".":
            is_integer = False
            self.pos += 1
            if self.pos >= len(text) or not _is_digit(text[self.pos]):
                self.error(ErrorCode.MalformedJson, "bad fraction")
            while self.pos < len(text) and _is_digit(text[self.pos]):
                self.pos += 1
        if self.pos < len(text) and text[self.pos] in "eE":
            is_integer = False
            self.pos += 1
            if self.pos < len(text) and text[self.pos] in "+-":
                self.pos += 1
            if self.pos >= len(text) or not _is_digit(text[self.pos]):
                self.error(ErrorCode.MalformedJson, "bad exponent")
            while self.pos < len(text) and _is_digit(text[self.pos]):
                self.pos += 1

        raw = text[start:self.pos]
        try:
            value = float(raw)
        except (OverflowError, ValueError):
            self.error(ErrorCode.NonFiniteNumber, f"number out of finite range: {raw}")
        if not math.isfinite(value):
            self.error(ErrorCode.NonFiniteNumber, f"number out of finite range: {raw}")
        return JsonNumber(value, is_integer, raw)


def parse_json(text):
    """Parse strict JSON text. Raises ContractError with a stable error code."""
    if text is None:
        text = ""
    if not isinstance(text, str):
        raise ContractError(ErrorCode.MalformedJson, "input must be text")
    return _Parser(text).parse_document()
