"""Deterministic proposal service for the Alpha loopback contract (test driver, no model).

Speaks newline-delimited JSON on 127.0.0.1 (see docs/TRANSPORT.md):
  client -> {"ctl":"auth","token":...}                     (must be the first line)
  server -> {"ctl":"hello","offer":{...HandshakeOffer...}}
  client -> {"ctl":"begin","session":S,"generation":G}     (before historical replays)
  client -> {"ctl":"sync", ...confirmed target...}
  server -> {"ctl":"synced", ...durable journal state...}
  client -> {"ctl":"ready","session":S,"generation":G}     (after checked sync)
  client -> {"type":"observe"|"replay", ...}               (WorldMessage objects)
  server -> {"type":"reconcile"|"propose"|"ack", ...}      (WorldMessage objects)
  server -> {"ctl":"error","error":"..."}                  (journal/protocol failure)

The service uses the real life journal (`LifeJournal`) and the real contract parser. Its
policy is deterministic: for every `observe` it sends the next scripted action as `propose`
(or stays silent when the script is exhausted), and it acknowledges every applied or
duplicate `result`. Every world event is applied in sequence order; a journal conflict is
reported and locks the journal.
"""
from __future__ import annotations

import json
import os
import secrets
import socket
import time
from pathlib import Path

from . import contract
from .journal import LifeJournal, JournalError
from .strict_json import parse_json, ContractError
from .image_wire import ImageWire

WIRE_VERSION = 1
MAX_LINE = 65536
CTL = "ctl"


def _encode(obj) -> bytes:
    return (json.dumps(obj, separators=(",", ":"), ensure_ascii=True) + "\n").encode("ascii")


def parse_script(text: str):
    """'gehen:0.4,drehen:90,interagieren' -> list of action dicts (cycles in the service)."""
    actions = []
    for item in (text or "").split(","):
        item = item.strip()
        if not item:
            continue
        parts = item.split(":")
        kind = parts[0]
        if kind == "gehen":
            actions.append({"kind": "gehen", "distance_m": float(parts[1])})
        elif kind == "drehen":
            actions.append({"kind": "drehen", "degrees": float(parts[1])})
        elif kind == "schauen":
            actions.append({"kind": "schauen", "yaw_deg": float(parts[1]), "pitch_deg": float(parts[2])})
        elif kind == "interagieren":
            actions.append({"kind": "interagieren"})
        else:
            raise ValueError("unknown script action %r" % item)
    return actions


class DeterministicService:
    """One-client-at-a-time loopback service around LifeJournal."""

    def __init__(self, profile_root, world, revision, line, script,
                 think_ms=0, token=None, drop_acks=0, token_required=True):
        root = Path(profile_root)
        if root.exists() and (root / "snapshot" / "profile.json").exists():
            self.journal = LifeJournal.load(root)
        else:
            self.journal = LifeJournal.create(root)
        self.world = world
        self.revision = revision
        self.line = line
        self.script = list(script)
        self.think_ms = int(think_ms)
        self.token = token or secrets.token_hex(16)
        self.token_required = token_required
        self._drop_acks_left = int(drop_acks)
        self._script_index = 0
        self.session = None
        self.generation = None
        self.errors = 0
        self.phase = "unbound"
        self.image_wire = ImageWire()
        self.frames_received = 0
        self.image_bytes_received = 0

    @property
    def proposal_mode(self):
        """Policy capability; default deterministic/test behavior unchanged."""
        return "service" if self.script else "synthetic"

    # ------------------------------------------------------------------ frames

    def make_offer(self) -> dict:
        open_op = None
        for op, info in self.journal.ops.items():
            if isinstance(info, dict) and info.get("status") == "open":
                open_op = op
        return {
            "version": contract.VERSION,
            "world": self.journal.world or self.world,
            "revision": self.journal.revision or self.revision,
            "line": self.journal.line or self.line,
            "profile_key": self.journal.profile_key,
            "processed_seq": self.journal.last_seq,
            "sim_ms": self.journal.sim_ms,
            "open_op": open_op,
            "paused": bool(self.journal.locked),
        }

    def _header(self, kind: str, session: str, generation: int) -> dict:
        return {"v": contract.VERSION, "type": kind, "session": session,
                "world": self.journal.world or self.world,
                "revision": self.journal.revision or self.revision,
                "line": self.journal.line or self.line,
                "generation": generation}

    def _check_binding(self, session, generation):
        if self.phase == "unbound" or type(generation) is not int or session != self.session or generation != self.generation:
            raise ValueError("stale or unbound session/generation")

    def on_begin(self, session, generation):
        if self.phase != "unbound":
            raise ValueError("connection already bound")
        if not contract.is_valid_id(session) or type(generation) is not int or not 1 <= generation <= contract.MAX_SAFE_INTEGER:
            raise ValueError("invalid session or generation")
        if self.journal.locked:
            raise JournalError("journal is locked")
        self.session = session
        self.generation = generation
        self.phase = "reconciling"

    def on_sync(self, session, generation, processed_seq, sim_ms, open_op):
        self._check_binding(session, generation)
        if self.phase != "reconciling" or self.journal.locked:
            raise ValueError("sync outside permitted reconciliation")
        offer = self.make_offer()
        if type(processed_seq) is not int or type(sim_ms) is not int or (
            processed_seq, sim_ms, open_op
        ) != (offer["processed_seq"], offer["sim_ms"], offer["open_op"]):
            raise ValueError("sync target differs from durable journal")
        self.phase = "synced"
        return {"ctl": "synced", "session": session, "generation": generation,
                "processed_seq": processed_seq, "sim_ms": sim_ms, "open_op": open_op}

    def on_ready(self, session: str, generation: int):
        self._check_binding(session, generation)
        if self.phase != "synced" or self.journal.locked or self.make_offer()["open_op"] is not None:
            raise ValueError("ready without completed reconciliation")
        self.phase = "ready"
        return []

    def on_world_message(self, obj: dict, session: str | None, generation: int | None):
        """Validate the complete current envelope; historical record keeps its provenance."""
        self._check_binding(session, generation)
        try:
            msg = contract.parse_message(json.dumps(obj, separators=(",", ":"), allow_nan=False))
        except ContractError as exc:
            raise ValueError(f"invalid world message: {exc}") from exc
        self._check_binding(msg.session, msg.generation)
        expected = (self.journal.world or self.world, self.journal.revision or self.revision,
                    self.journal.line or self.line)
        if (msg.world, msg.revision, msg.line) != expected:
            raise ValueError("foreign world binding")
        if msg.kind == "observe":
            if self.phase != "ready" or self.journal.locked:
                raise ValueError("observe before ready")
            if msg.seq != self.journal.last_seq:
                raise ValueError("observe refers to a different journal sequence")
            png, digest = self.image_wire.consume(msg)
            self.frames_received += 1
            self.image_bytes_received += len(png)
            if self.frames_received == 1 or self.frames_received % 100 == 0:
                print(f"FRAME_OK count={self.frames_received} bytes={self.image_bytes_received} last_sha256={digest} size={msg.image.width}x{msg.image.height}", flush=True)
            return self._propose_for(contract.message_to_dict(msg), png)
        if msg.kind == "replay":
            if self.phase not in ("reconciling", "ready"):
                raise ValueError("replay outside permitted phase")
            record = msg.record
            try:
                self.journal.apply_world_event(record)
            except JournalError:
                self.errors += 1
                raise
            if record.kind != "result" or self.phase != "ready":
                return []  # no ACK before Unity has completed reconciliation
            if self._drop_acks_left > 0:
                self._drop_acks_left -= 1
                return []
            ack = self._header("ack", self.session, self.generation)
            ack["op"], ack["seq"] = record.op, record.seq
            self.journal.apply_ack(json.dumps(ack, separators=(",", ":")))
            return [ack]
        raise ValueError("unexpected world message type %r" % msg.kind)

    def _propose_for(self, observe: dict, png: bytes):
        # Deterministic test policy deliberately ignores the verified sensor pixels.
        if not self.script:
            return []  # silence is a valid policy result
        action = self.script[self._script_index % len(self.script)]
        self._script_index += 1
        if self.think_ms:
            time.sleep(self.think_ms / 1000.0)
        msg = self._header("propose", observe["session"], observe["generation"])
        msg.update({
            "frame": observe["frame"],
            "pose_seq": observe["pose_seq"],
            "op": observe["op"],
            "action": action,
            "base_seq": observe["seq"],
        })
        return [msg]

    # ------------------------------------------------------------------ socket server

    def _recv_line(self, buf: bytearray, conn: socket.socket):
        """Reads one newline-terminated frame (bounded). Returns None on EOF/oversize close."""
        while True:
            idx = buf.find(b"\n")
            if idx >= 0:
                if idx + 1 > MAX_LINE:
                    return None
                line = bytes(buf[:idx])
                del buf[:idx + 1]
                return line
            if len(buf) >= MAX_LINE:
                return None  # oversize framing: drop the connection, fresh reconnect re-handshakes
            chunk = conn.recv(4096)
            if not chunk:
                return None
            buf.extend(chunk)

    def serve_connection(self, conn: socket.socket, stop_event=None):
        """Serves one authenticated connection until it closes or a protocol error occurs."""
        buf = bytearray()
        conn.settimeout(0.5)
        authed = False
        self.phase, self.session, self.generation = "unbound", None, None
        self.image_wire.reset()
        try:
            while stop_event is None or not stop_event.is_set():
                try:
                    line = self._recv_line(buf, conn)
                except socket.timeout:
                    continue
                except OSError:
                    return
                if line is None:
                    return
                if not line:
                    continue
                try:
                    raw = line.decode("utf-8", errors="strict")
                    parse_json(raw)  # rejects duplicate keys, nonfinite numbers and excessive depth
                    obj = json.loads(raw)
                except Exception:  # malformed transport frame: controlled rejection, no effect
                    self.errors += 1
                    conn.sendall(_encode({"ctl": "error", "error": "malformed frame"}))
                    return
                if not isinstance(obj, dict):
                    self.errors += 1
                    continue
                if not authed:
                    if (set(obj) == {CTL, "token", "wire_version"} and obj.get(CTL) == "auth"
                            and type(obj.get("wire_version")) is int and obj["wire_version"] == WIRE_VERSION
                            and isinstance(obj.get("token"), str)
                            and (not self.token_required or secrets.compare_digest(obj["token"].encode(), self.token.encode()))):
                        authed = True
                        conn.sendall(_encode({"ctl": "hello", "offer": self.make_offer(), "wire_version": WIRE_VERSION}))
                    else:
                        self.errors += 1
                        conn.sendall(_encode({"ctl": "error", "error": "auth failed"}))
                        return
                    continue
                ctl = obj.get(CTL)
                try:
                    if ctl == "begin" and set(obj) == {CTL, "session", "generation"}:
                        self.on_begin(obj["session"], obj["generation"])
                        continue
                    if ctl == "sync" and set(obj) == {CTL, "session", "generation", "processed_seq", "sim_ms", "open_op"}:
                        conn.sendall(_encode(self.on_sync(obj["session"], obj["generation"],
                                                        obj["processed_seq"], obj["sim_ms"], obj["open_op"])))
                        continue
                    if ctl == "ready" and set(obj) == {CTL, "session", "generation"}:
                        self.on_ready(obj["session"], obj["generation"])
                        continue
                    if ctl in ("image_begin", "image_chunk"):
                        self._check_binding(obj.get("session"), obj.get("generation"))
                        if self.phase != "ready" or self.journal.locked:
                            raise ValueError("image before ready")
                        if ctl == "image_begin": self.image_wire.begin(obj, self.journal.last_seq)
                        else: self.image_wire.chunk(obj)
                        continue
                    if ctl == "blocked" and set(obj) == {CTL, "error"}:
                        return
                    if "type" in obj and CTL not in obj:
                        for msg in self.on_world_message(obj, self.session, self.generation):
                            conn.sendall(_encode(msg))
                        continue
                    raise ValueError("unknown control frame")
                except JournalError as exc:
                    self.session = None
                    conn.sendall(_encode({"ctl": "error", "error": "journal: %s" % exc}))
                    return
                except (ValueError, KeyError, TypeError) as exc:
                    self.errors += 1
                    conn.sendall(_encode({"ctl": "error", "error": "bad message: %s" % exc}))
                    return
        except OSError:
            return
        finally:
            self.image_wire.reset()
            self.phase, self.session, self.generation = "unbound", None, None
            try:
                conn.close()
            except OSError:
                pass

    def serve(self, rundir, stop_event=None, ready_callback=None):
        """Listens on an ephemeral 127.0.0.1 port, writes service.json into rundir."""
        rundir = Path(rundir)
        rundir.mkdir(parents=True, exist_ok=True)
        srv = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        srv.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        srv.bind(("127.0.0.1", 0))
        srv.listen(4)
        srv.settimeout(0.25)
        port = srv.getsockname()[1]
        info = {"port": port, "wire_version": WIRE_VERSION, "token": self.token, "pid": os.getpid(), "profile_key": self.journal.profile_key,
                "proposal_mode": self.proposal_mode}
        tmp = rundir / ("service.json." + secrets.token_hex(8) + ".tmp")
        fd = os.open(tmp, os.O_CREAT | os.O_EXCL | os.O_WRONLY, 0o600)
        with os.fdopen(fd, "w", encoding="utf-8") as fh:
            json.dump(info, fh)
            fh.flush()
            os.fsync(fh.fileno())
        os.replace(tmp, rundir / "service.json")
        if ready_callback is not None:
            ready_callback(port)
        try:
            while stop_event is None or not stop_event.is_set():
                try:
                    conn, _ = srv.accept()
                except socket.timeout:
                    continue
                except OSError:
                    break
                self.serve_connection(conn, stop_event)
        finally:
            try:
                srv.close()
            except OSError:
                pass
            self.journal.close()
