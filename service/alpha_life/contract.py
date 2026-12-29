"""Wire contract v1 for the BlenderMind Alpha life service.

Mirrors Assets/Alpha/Contract/Messages.cs (message model and validation rules)
and Assets/Alpha/Contract/StrictJson.cs (strict JSON parser, see strict_json.py).
"""

from __future__ import annotations

import json
import math
import re
from dataclasses import dataclass

from .strict_json import (
    ErrorCode,
    ContractError,
    JsonNumber,
    MAX_STRING_CHARS,
    parse_json,
    utf16_len,
)

VERSION = 1
MAX_ID_LENGTH = 32
MIN_IMAGE_SIDE = 16
MAX_IMAGE_SIDE = 4096
MAX_SAFE_INTEGER = 2**53 - 1  # 9007199254740991
MIN_REMAINING_MS = 1
MAX_REMAINING_MS = 600000
MAX_GLANCE_YAW_DEG = 60.0
MAX_GLANCE_PITCH_DEG = 30.0
MIN_TURN_DEG = 0.5
MAX_TURN_DEG = 180.0
MIN_GO_METERS = 0.05
MAX_GO_METERS = 2.0
MAX_POSE_VALUE = 1e6

MESSAGE_TYPES = ("observe", "propose", "accept", "result", "progress", "tick", "ack", "reconcile", "replay")
WORLD_EVENT_TYPES = ("result", "progress", "tick", "accept")
ACTION_KINDS = ("schauen", "drehen", "gehen", "interagieren")
STATUSES = ("applied", "no_effect", "aborted")
LOADS = ("none", "present")
IMAGE_FORMATS = ("png",)

_ID_RE = re.compile(r"[A-Za-z0-9][A-Za-z0-9_-]{0,31}")


def is_valid_id(value) -> bool:
    """1..32 chars, first [A-Za-z0-9], rest [A-Za-z0-9_-] (ASCII only)."""
    return isinstance(value, str) and _ID_RE.fullmatch(value) is not None


@dataclass(slots=True)
class ImageInfo:
    format: str
    width: int
    height: int


@dataclass(slots=True)
class ActionSpec:
    kind: str
    yaw_deg: float = 0.0      # schauen
    pitch_deg: float = 0.0    # schauen
    degrees: float = 0.0      # drehen
    distance_m: float = 0.0   # gehen


@dataclass(slots=True)
class Sensed:
    contact: bool | None = None
    load: str | None = None


@dataclass(slots=True)
class Pose:
    x: float
    y: float
    z: float
    body_yaw_deg: float
    head_yaw_deg: float
    head_pitch_deg: float

    def __hash__(self) -> int:
        return hash((self.x, self.y, self.z, self.body_yaw_deg,
                     self.head_yaw_deg, self.head_pitch_deg))


@dataclass(slots=True)
class Message:
    kind: str
    v: int = VERSION
    session: str | None = None
    world: str | None = None
    revision: str | None = None
    line: str | None = None
    generation: int = 0
    seq: int = 0
    frame: str | None = None
    op: str | None = None
    pose_seq: int = 0
    sim_ms: int = 0
    from_ms: int = 0
    base_seq: int = 0
    remaining_ms: int = 0
    after_seq: int = 0
    status: str | None = None
    image: ImageInfo | None = None
    action: ActionSpec | None = None
    sensed: Sensed | None = None
    pose: Pose | None = None
    record: "Message | None" = None
    has_op: bool = False

    @property
    def type(self) -> str:
        return self.kind

    @property
    def is_world_event(self) -> bool:
        return self.kind in WORLD_EVENT_TYPES

    def __hash__(self) -> int:
        return hash((
            self.kind, self.v, self.session, self.world, self.revision, self.line,
            self.generation, self.seq, self.frame, self.op, self.pose_seq, self.sim_ms,
            self.from_ms, self.base_seq, self.remaining_ms, self.after_seq, self.status,
            None if self.image is None else
            (self.image.format, self.image.width, self.image.height),
            None if self.action is None else
            (self.action.kind, self.action.yaw_deg, self.action.pitch_deg,
             self.action.degrees, self.action.distance_m),
            None if self.sensed is None else (self.sensed.contact, self.sensed.load),
            None if self.pose is None else
            (self.pose.x, self.pose.y, self.pose.z, self.pose.body_yaw_deg,
             self.pose.head_yaw_deg, self.pose.head_pitch_deg),
            self.record, self.has_op,
        ))


def _action_to_dict(a: ActionSpec) -> dict:
    d = {"kind": a.kind}
    if a.kind == "schauen":
        d["yaw_deg"] = a.yaw_deg
        d["pitch_deg"] = a.pitch_deg
    elif a.kind == "drehen":
        d["degrees"] = a.degrees
    elif a.kind == "gehen":
        d["distance_m"] = a.distance_m
    return d


def _sensed_to_dict(s: Sensed | None) -> dict:
    d = {}
    if s is not None:
        if s.contact is not None:
            d["contact"] = s.contact
        if s.load is not None:
            d["load"] = s.load
    return d


def _pose_to_dict(p: Pose) -> dict:
    return {
        "x": p.x,
        "y": p.y,
        "z": p.z,
        "body_yaw_deg": p.body_yaw_deg,
        "head_yaw_deg": p.head_yaw_deg,
        "head_pitch_deg": p.head_pitch_deg,
    }


def message_to_dict(m: Message) -> dict:
    """Full-fidelity dict of a parsed message (same fields/order as MessageWriter.ToJson)."""
    d = {
        "v": m.v,
        "type": m.kind,
        "session": m.session,
        "world": m.world,
        "revision": m.revision,
        "line": m.line,
        "generation": m.generation,
    }
    if m.kind == "observe":
        d.update(seq=m.seq, frame=m.frame, pose_seq=m.pose_seq, op=m.op, sim_ms=m.sim_ms,
                 remaining_ms=m.remaining_ms,
                 image={"format": m.image.format, "width": m.image.width, "height": m.image.height})
    elif m.kind == "propose":
        d.update(frame=m.frame, pose_seq=m.pose_seq, op=m.op, action=_action_to_dict(m.action),
                 base_seq=m.base_seq)
    elif m.kind == "accept":
        # Canonical wire order (same as MessageWriter.ToJson on the C# side).
        d.update(seq=m.seq, sim_ms=m.sim_ms, from_ms=m.from_ms, op=m.op,
                 base_seq=m.base_seq, frame=m.frame, pose_seq=m.pose_seq,
                 action=_action_to_dict(m.action))
    elif m.kind == "result":
        d.update(frame=m.frame, op=m.op, seq=m.seq, status=m.status, sim_ms=m.sim_ms,
                 sensed=_sensed_to_dict(m.sensed), pose_seq=m.pose_seq, base_seq=m.base_seq,
                 from_ms=m.from_ms)
        if m.pose is not None:
            d["pose"] = _pose_to_dict(m.pose)
    elif m.kind == "progress":
        d.update(frame=m.frame, op=m.op, seq=m.seq, sim_ms=m.sim_ms, from_ms=m.from_ms,
                 pose_seq=m.pose_seq, sensed=_sensed_to_dict(m.sensed))
    elif m.kind == "tick":
        d.update(seq=m.seq, sim_ms=m.sim_ms, from_ms=m.from_ms)
        if m.pose is not None:
            d.update(pose_seq=m.pose_seq, pose=_pose_to_dict(m.pose))
    elif m.kind == "ack":
        d.update(op=m.op, seq=m.seq)
    elif m.kind == "reconcile":
        d["after_seq"] = m.after_seq
        if m.has_op:
            d["op"] = m.op
    elif m.kind == "replay":
        d["record"] = message_to_dict(m.record)
    return d


_MISSING = object()


class _Reader:
    """Field reader mirroring Messages.cs Reader: the first error wins."""

    def __init__(self, obj: dict, path: str):
        self.o = obj
        self.path = path

    def fail(self, code: str, detail: str):
        raise ContractError(code, detail)

    def only(self, allowed) -> None:
        for key in self.o:
            if key not in allowed:
                self.fail(ErrorCode.UnknownField, f"unknown field '{self.path}.{key}'")

    def bad_value(self, detail: str):
        self.fail(ErrorCode.BadValue, f"{self.path}.{detail}")

    def req(self, name: str):
        value = self.o.get(name, _MISSING)
        if value is _MISSING:
            self.fail(ErrorCode.MissingField, f"{self.path}.{name}")
        return value

    def req_string(self, name: str) -> str:
        value = self.req(name)
        if not isinstance(value, str):
            self.fail(ErrorCode.WrongType, f"{self.path}.{name} must be a string")
        if utf16_len(value) > MAX_STRING_CHARS:
            self.fail(ErrorCode.TooLarge, f"{self.path}.{name} too long")
        return value

    def req_id(self, name: str) -> str:
        value = self.req_string(name)
        if not is_valid_id(value):
            self.fail(ErrorCode.BadValue, f"{self.path}.{name} is not a valid id")
        return value

    def req_enum(self, name: str, allowed) -> str:
        value = self.req_string(name)
        if value not in allowed:
            self.fail(ErrorCode.BadValue, f"{self.path}.{name} must be one of {','.join(allowed)}")
        return value

    def req_int(self, name: str, lo: int, hi: int) -> int:
        value = self.req(name)
        if not isinstance(value, JsonNumber):
            self.fail(ErrorCode.WrongType, f"{self.path}.{name} must be an integer")
        if not value.is_integer:
            self.fail(ErrorCode.WrongType, f"{self.path}.{name} must be an integer, got '{value.raw}'")
        try:
            number = int(value.raw)
        except ValueError:
            self.fail(ErrorCode.BadValue, f"{self.path}.{name} out of range")
        if number < -(2**63) or number > 2**63 - 1:
            self.fail(ErrorCode.BadValue, f"{self.path}.{name} out of range")
        if number < lo or number > hi:
            self.fail(ErrorCode.BadValue, f"{self.path}.{name} out of range [{lo},{hi}]")
        return number

    def req_number(self, name: str, lo: float, hi: float) -> float:
        value = self.req(name)
        if not isinstance(value, JsonNumber):
            self.fail(ErrorCode.WrongType, f"{self.path}.{name} must be a number")
        if not math.isfinite(value.value):
            self.fail(ErrorCode.NonFiniteNumber, f"{self.path}.{name} is not finite")
        if value.value < lo or value.value > hi:
            self.fail(ErrorCode.BadValue, f"{self.path}.{name} out of range [{lo},{hi}]")
        return value.value

    def req_object(self, name: str) -> dict:
        value = self.req(name)
        if not isinstance(value, dict):
            self.fail(ErrorCode.WrongType, f"{self.path}.{name} must be an object")
        return value


def _parse_image(r: _Reader, name: str) -> ImageInfo:
    o = r.req_object(name)
    sub = _Reader(o, name)
    sub.only(("format", "width", "height"))
    return ImageInfo(
        format=sub.req_enum("format", IMAGE_FORMATS),
        width=sub.req_int("width", MIN_IMAGE_SIDE, MAX_IMAGE_SIDE),
        height=sub.req_int("height", MIN_IMAGE_SIDE, MAX_IMAGE_SIDE),
    )


def _parse_sensed(r: _Reader, name: str) -> Sensed:
    o = r.req_object(name)
    sub = _Reader(o, name)
    sub.only(("contact", "load"))
    s = Sensed()
    if "contact" in o:
        v = o["contact"]
        if type(v) is not bool:
            sub.fail(ErrorCode.WrongType, f"{name}.contact must be a boolean")
        s.contact = v
    if "load" in o:
        v = o["load"]
        if not isinstance(v, str):
            sub.fail(ErrorCode.WrongType, f"{name}.load must be a string")
        if v not in LOADS:
            sub.fail(ErrorCode.BadValue, f"{name}.load must be one of {','.join(LOADS)}")
        s.load = v
    return s


def _parse_pose(r: _Reader, name: str) -> Pose:
    o = r.req_object(name)
    sub = _Reader(o, name)
    sub.only(("x", "y", "z", "body_yaw_deg", "head_yaw_deg", "head_pitch_deg"))
    lo, hi = -MAX_POSE_VALUE, MAX_POSE_VALUE
    return Pose(
        x=sub.req_number("x", lo, hi),
        y=sub.req_number("y", lo, hi),
        z=sub.req_number("z", lo, hi),
        body_yaw_deg=sub.req_number("body_yaw_deg", lo, hi),
        head_yaw_deg=sub.req_number("head_yaw_deg", lo, hi),
        head_pitch_deg=sub.req_number("head_pitch_deg", lo, hi),
    )


def _parse_action(r: _Reader, name: str) -> ActionSpec:
    o = r.req_object(name)
    sub = _Reader(o, name)
    kind = sub.req_string("kind")
    if kind not in ACTION_KINDS:
        sub.bad_value(f"unknown action kind '{kind}'")
    a = ActionSpec(kind=kind)
    if kind == "schauen":
        sub.only(("kind", "yaw_deg", "pitch_deg"))
        a.yaw_deg = sub.req_number("yaw_deg", -MAX_GLANCE_YAW_DEG, MAX_GLANCE_YAW_DEG)
        a.pitch_deg = sub.req_number("pitch_deg", -MAX_GLANCE_PITCH_DEG, MAX_GLANCE_PITCH_DEG)
        if abs(a.yaw_deg) < 1e-9 and abs(a.pitch_deg) < 1e-9:
            sub.bad_value("glance must change the view")
    elif kind == "drehen":
        sub.only(("kind", "degrees"))
        a.degrees = sub.req_number("degrees", -MAX_TURN_DEG, MAX_TURN_DEG)
        if abs(a.degrees) < MIN_TURN_DEG:
            sub.bad_value(f"turn must be at least {MIN_TURN_DEG} degrees")
    elif kind == "gehen":
        sub.only(("kind", "distance_m"))
        a.distance_m = sub.req_number("distance_m", MIN_GO_METERS, MAX_GO_METERS)
    else:  # interagieren
        sub.only(("kind",))
    return a


COMMON_FIELDS = ("v", "type", "session", "world", "revision", "line", "generation")
SPECIFIC_FIELDS = {
    "observe": ("seq", "frame", "pose_seq", "op", "sim_ms", "remaining_ms", "image"),
    "propose": ("frame", "pose_seq", "op", "action", "base_seq"),
    "accept": ("seq", "sim_ms", "from_ms", "op", "base_seq", "frame", "pose_seq", "action"),
    "result": ("frame", "op", "seq", "status", "sim_ms", "sensed", "pose_seq", "base_seq",
               "from_ms", "pose"),
    "progress": ("frame", "op", "seq", "sim_ms", "from_ms", "pose_seq", "sensed"),
    "tick": ("seq", "sim_ms", "from_ms", "pose", "pose_seq"),
    "ack": ("op", "seq"),
    "reconcile": ("after_seq", "op"),
    "replay": ("record",),
}


def _parse_message_value(root, embedded: bool = False) -> Message:
    if not isinstance(root, dict):
        raise ContractError(ErrorCode.MalformedJson, "root must be an object")

    if "v" not in root:
        raise ContractError(ErrorCode.MissingField, "v")
    v = root["v"]
    if not isinstance(v, JsonNumber) or not v.is_integer:
        raise ContractError(ErrorCode.WrongType, "v must be an integer")
    if v.value != VERSION:
        raise ContractError(ErrorCode.UnknownVersion, f"unsupported version {v.raw}")

    if "type" not in root:
        raise ContractError(ErrorCode.MissingField, "type")
    t = root["type"]
    if not isinstance(t, str):
        raise ContractError(ErrorCode.WrongType, "type must be a string")
    kind = t
    if kind not in MESSAGE_TYPES:
        raise ContractError(ErrorCode.UnknownType, f"unknown type '{t}'")
    if embedded and kind not in WORLD_EVENT_TYPES:
        raise ContractError(ErrorCode.BadValue, f"embedded record must be a world event, got '{t}'")

    r = _Reader(root, "message")
    r.only(COMMON_FIELDS + SPECIFIC_FIELDS[kind])

    m = Message(kind=kind)
    m.session = r.req_id("session")
    m.world = r.req_id("world")
    m.revision = r.req_id("revision")
    m.line = r.req_id("line")
    m.generation = r.req_int("generation", 0, MAX_SAFE_INTEGER)

    if kind == "observe":
        m.seq = r.req_int("seq", 0, MAX_SAFE_INTEGER)
        m.frame = r.req_id("frame")
        m.pose_seq = r.req_int("pose_seq", 0, MAX_SAFE_INTEGER)
        m.op = r.req_id("op")
        m.sim_ms = r.req_int("sim_ms", 0, MAX_SAFE_INTEGER)
        m.remaining_ms = r.req_int("remaining_ms", MIN_REMAINING_MS, MAX_REMAINING_MS)
        m.image = _parse_image(r, "image")
    elif kind == "propose":
        m.frame = r.req_id("frame")
        m.pose_seq = r.req_int("pose_seq", 0, MAX_SAFE_INTEGER)
        m.op = r.req_id("op")
        m.action = _parse_action(r, "action")
        m.base_seq = r.req_int("base_seq", 0, MAX_SAFE_INTEGER)
    elif kind == "accept":
        m.seq = r.req_int("seq", 0, MAX_SAFE_INTEGER)
        m.sim_ms = r.req_int("sim_ms", 0, MAX_SAFE_INTEGER)
        m.from_ms = r.req_int("from_ms", 0, MAX_SAFE_INTEGER)
        m.op = r.req_id("op")
        m.base_seq = r.req_int("base_seq", 0, MAX_SAFE_INTEGER)
        m.frame = r.req_id("frame")
        m.pose_seq = r.req_int("pose_seq", 0, MAX_SAFE_INTEGER)
        m.action = _parse_action(r, "action")
        if m.from_ms > m.sim_ms:
            r.bad_value("from_ms must not exceed sim_ms")
        if m.base_seq >= m.seq:
            r.bad_value("base_seq must be lower than seq")
    elif kind == "result":
        m.frame = r.req_id("frame")
        m.op = r.req_id("op")
        m.seq = r.req_int("seq", 0, MAX_SAFE_INTEGER)
        m.status = r.req_enum("status", STATUSES)
        m.sim_ms = r.req_int("sim_ms", 0, MAX_SAFE_INTEGER)
        m.sensed = _parse_sensed(r, "sensed")
        m.pose_seq = r.req_int("pose_seq", 0, MAX_SAFE_INTEGER)
        m.base_seq = r.req_int("base_seq", 0, MAX_SAFE_INTEGER)
        m.from_ms = r.req_int("from_ms", 0, MAX_SAFE_INTEGER)
        if m.from_ms > m.sim_ms:
            r.bad_value("from_ms must not exceed sim_ms")
        if m.base_seq >= m.seq:
            r.bad_value("base_seq must be lower than seq")
        if "pose" in root:
            m.pose = _parse_pose(r, "pose")
    elif kind == "progress":
        m.frame = r.req_id("frame")
        m.op = r.req_id("op")
        m.seq = r.req_int("seq", 0, MAX_SAFE_INTEGER)
        m.sim_ms = r.req_int("sim_ms", 0, MAX_SAFE_INTEGER)
        m.from_ms = r.req_int("from_ms", 0, MAX_SAFE_INTEGER)
        m.pose_seq = r.req_int("pose_seq", 0, MAX_SAFE_INTEGER)
        m.sensed = _parse_sensed(r, "sensed")
        if m.from_ms > m.sim_ms:
            r.bad_value("from_ms must not exceed sim_ms")
    elif kind == "tick":
        m.seq = r.req_int("seq", 0, MAX_SAFE_INTEGER)
        m.sim_ms = r.req_int("sim_ms", 0, MAX_SAFE_INTEGER)
        m.from_ms = r.req_int("from_ms", 0, MAX_SAFE_INTEGER)
        if m.from_ms > m.sim_ms:
            r.bad_value("from_ms must not exceed sim_ms")
        if ("pose" in root) != ("pose_seq" in root):
            r.bad_value("tick requires pose and pose_seq together")
        if "pose" in root:
            m.pose = _parse_pose(r, "pose")
            m.pose_seq = r.req_int("pose_seq", 1, MAX_SAFE_INTEGER)
    elif kind == "ack":
        m.op = r.req_id("op")
        m.seq = r.req_int("seq", 0, MAX_SAFE_INTEGER)
    elif kind == "reconcile":
        m.after_seq = r.req_int("after_seq", 0, MAX_SAFE_INTEGER)
        if "op" in root:
            op_value = root["op"]
            if not isinstance(op_value, str):
                r.fail(ErrorCode.WrongType, "message.op must be a string")
            if not is_valid_id(op_value):
                r.fail(ErrorCode.BadValue, "message.op is not a valid id")
            m.op = op_value
            m.has_op = True
    elif kind == "replay":
        if "record" not in root:
            r.fail(ErrorCode.MissingField, "message.record")
        rec_value = root["record"]
        if not isinstance(rec_value, dict):
            r.fail(ErrorCode.WrongType, "message.record must be an object")
        try:
            record = _parse_message_value(rec_value, embedded=True)
        except ContractError as exc:
            raise ContractError(exc.code, "record." + exc.detail) from None
        if record.world != m.world or record.revision != m.revision or record.line != m.line:
            raise ContractError(ErrorCode.BindingMismatch, "record binding differs from outer binding")
        m.record = record
    return m


def parse_message(text) -> Message:
    """Parse and validate one wire message. Raises ContractError."""
    return _parse_message_value(parse_json(text), embedded=False)


def to_wire(message: Message) -> str:
    """Serialize a message in canonical wire field order (no whitespace)."""
    return json.dumps(message_to_dict(message), separators=(",", ":"), ensure_ascii=False)


def try_parse_message(text):
    """Return (message, None) on success or (None, ContractError) on failure."""
    try:
        return parse_message(text), None
    except ContractError as exc:
        return None, exc


__all__ = [
    "ActionSpec", "ContractError", "ErrorCode", "ImageInfo", "Message", "Pose", "Sensed",
    "is_valid_id", "message_to_dict", "parse_message", "to_wire", "try_parse_message",
]
