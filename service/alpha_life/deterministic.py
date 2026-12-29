"""Deterministic proposal service for the Alpha loopback contract (test driver, no model).

Wire protocol (docs/TRANSPORT.md), newline-delimited JSON on 127.0.0.1:
  client -> {"ctl":"auth","token":...}                        must be the first line
  server -> {"ctl":"hello","offer":{...HandshakeOffer...}}
  client -> {"ctl":"sync","seq":N}                            "confirm durable state up to N"
  server -> {"ctl":"confirmed","processed_seq":N,"sim_ms":N,"open_op":...|null}
  client -> {"ctl":"ready","session":S,"generation":G}        sets the active binding
  client -> {"ctl":"generation","session":S,"generation":G}   controlled handover (G = current+1)
  server -> {"ctl":"generation_ok","generation":G}
  client -> WorldMessage {"type":"observe"|"replay", ...}
  server -> WorldMessage {"type":"reconcile"|"propose"|"ack", ...}
  server -> {"ctl":"error","error":"..."}

Binding rules (review P0-1):
- Every inbound WorldMessage is parsed by the strict contract parser.
- The active binding (session, generation) is set only by `ready` / `generation`; an `observe`
  never changes it.
- A `replay` envelope must carry the active session/generation; its embedded record keeps its
  historical origin (old session/generation of the original record).
- ACKs and all outgoing messages carry the ACTIVE binding, never the historical record binding.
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


class ProtocolError(Exception):
    """Controlled rejection of an unauthorised or malformed frame (never journaled)."""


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
        self._sync_target = None
        self.errors = 0

    # ------------------------------------------------------------------ binding

    def _require_binding(self):
        if self.session is None or self.generation is None:
            raise ProtocolError("no active binding yet (ready missing)")
        return self.session, self.generation

    def _header(self, kind: str) -> dict:
        session, generation = self._require_binding()
        return {"v": contract.VERSION, "type": kind, "session": session,
                "world": self.journal.world or self.world,
                "revision": self.journal.revision or self.revision,
                "line": self.journal.line or self.line,
                "generation": generation}

    def _ctl(self, name: str, **fields) -> dict:
        out = {"ctl": name}
        out.update(fields)
        return out

    def set_ready(self, session, generation):
        """Controlled binding after the world's handshake confirmed durable state."""
        if not contract.is_valid_id(session):
            raise ProtocolError("ready.session invalid")
        if type(generation) is not int or generation < 1:
            raise ProtocolError("ready.generation invalid")
        if self.session == session and self.generation is not None and generation != self.generation:
            raise ProtocolError("ready.generation jump without handover")
        self.session = session
        self.generation = generation

    def advance_generation(self, session, generation):
        """Explicit controlled handover (pause/resume): same session, generation = current + 1."""
        cur_session, cur_gen = self._require_binding()
        if session != cur_session:
            raise ProtocolError("generation handover for a foreign session")
        if type(generation) is not int or generation != cur_gen + 1:
            raise ProtocolError("generation must be %d" % (cur_gen + 1))
        self.generation = generation
        return self._ctl("generation_ok", generation=generation)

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

    def _confirmed(self) -> dict:
        open_op = None
        for op, info in self.journal.ops.items():
            if isinstance(info, dict) and info.get("status") == "open":
                open_op = op
        return self._ctl("confirmed", processed_seq=self.journal.last_seq,
                         sim_ms=self.journal.sim_ms, open_op=open_op)

    def request_sync(self, seq):
        """World says: my durable journal ends at `seq`; confirm what you really stored."""
        if type(seq) is not int or seq < -1:
            raise ProtocolError("sync.seq invalid")
        if self.journal.last_seq == seq:
            self._sync_target = None
            return [self._confirmed()]
        if self.journal.last_seq > seq:
            raise ProtocolError("sync.seq %d is behind my journal %d" % (seq, self.journal.last_seq))
        self._sync_target = seq
        msg = self._header("reconcile")
        msg["after_seq"] = self.journal.last_seq
        return [msg]

    def _maybe_confirm(self):
        if self._sync_target is not None and self.journal.last_seq >= self._sync_target:
            self._sync_target = None
            return [self._confirmed()]
        return []

    # ------------------------------------------------------------------ world messages

    def on_world_message(self, obj: dict, session=None, generation=None):
        """Applies one strict WorldMessage (observe | replay) under the active binding.

        Returns the WorldMessages to send back. Raises ProtocolError / JournalError on conflict.
        The optional session/generation arguments are accepted for call compatibility only; the
        authoritative binding is the service's own active binding.
        """
        cur_session, cur_gen = self._require_binding()
        kind = obj.get("type")
        if kind not in ("observe", "replay"):
            raise ProtocolError("unsupported world message type %r" % kind)
        msg = contract.parse_message(json.dumps(obj, separators=(",", ":")))
        if msg.session != cur_session or msg.generation != cur_gen:
            raise ProtocolError("stale envelope binding %s/%s (active %s/%s)" %
                                (msg.session, msg.generation, cur_session, cur_gen))
        if kind == "observe":
            return self._propose_for(msg)
        record = msg.record
        if record is None:
            raise ProtocolError("replay without record")
        try:
            self.journal.apply_world_event(record)
        except JournalError:
            self.errors += 1
            raise
        out = []
        if record.kind == "result":
            if self._drop_acks_left > 0:
                self._drop_acks_left -= 1  # simulated lost ACK: no ack is sent
            else:
                ack = self._header("ack")
                ack["op"] = record.op
                ack["seq"] = record.seq
                self.journal.apply_ack(json.dumps(ack, separators=(",", ":")))
                out.append(ack)
        out.extend(self._maybe_confirm())
        return out

    def _propose_for(self, observe):
        if not self.script:
            return []  # silence is a valid policy result
        action = self.script[self._script_index % len(self.script)]
        self._script_index += 1
        if self.think_ms:
            time.sleep(self.think_ms / 1000.0)
        msg = self._header("propose")
        msg.update({
            "frame": observe.frame,
            "pose_seq": observe.pose_seq,
            "op": observe.op,
            "action": action,
            "base_seq": observe.seq,
        })
        return [msg]

    # ------------------------------------------------------------------ socket server

    def _recv_line(self, buf: bytearray, conn: socket.socket):
        """Reads one newline-terminated frame (bounded). Returns None on EOF/oversize close."""
        while True:
            idx = buf.find(b"\n")
            if idx >= 0:
                line = bytes(buf[:idx])
                del buf[:idx + 1]
                return line
            if len(buf) > MAX_LINE:
                return None  # oversize framing: drop the connection; a reconnect re-handshakes
            chunk = conn.recv(4096)
            if not chunk:
                return None
            buf.extend(chunk)

    def serve_connection(self, conn: socket.socket, stop_event=None):
        """Serves one authenticated connection until it closes or a protocol error occurs."""
        buf = bytearray()
        conn.settimeout(0.5)
        authed = False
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
                    obj = json.loads(line.decode("utf-8"))
                except Exception:  # malformed transport frame: controlled rejection, no effect
                    self.errors += 1
                    conn.sendall(_encode({"ctl": "error", "error": "malformed frame"}))
                    continue
                if not isinstance(obj, dict):
                    self.errors += 1
                    continue
                if not authed:
                    if obj.get(CTL) == "auth" and (not self.token_required or obj.get("token") == self.token):
                        authed = True
                        conn.sendall(_encode({"ctl": "hello", "offer": self.make_offer()}))
                    else:
                        self.errors += 1
                        conn.sendall(_encode({"ctl": "error", "error": "auth failed"}))
                        return
                    continue
                ctl = obj.get(CTL)
                try:
                    if ctl == "hello_request":
                        conn.sendall(_encode({"ctl": "hello", "offer": self.make_offer()}))
                    elif ctl == "ready":
                        self.set_ready(obj.get("session"), obj.get("generation"))
                        conn.sendall(_encode(self._ctl("ready_ok", generation=self.generation)))
                        msg = self._header("reconcile")
                        msg["after_seq"] = self.journal.last_seq
                        conn.sendall(_encode(msg))
                    elif ctl == "generation":
                        reply = self.advance_generation(obj.get("session"), obj.get("generation"))
                        conn.sendall(_encode(reply))
                    elif ctl == "sync":
                        for reply in self.request_sync(obj.get("seq")):
                            conn.sendall(_encode(reply))
                    elif ctl in ("reconcile", "ping"):
                        pass
                    elif "type" in obj:
                        for reply in self.on_world_message(obj):
                            conn.sendall(_encode(reply))
                    else:
                        raise ProtocolError("unknown frame")
                except ProtocolError as exc:
                    self.errors += 1
                    conn.sendall(_encode({"ctl": "error", "error": "protocol: %s" % exc}))
                except JournalError as exc:
                    conn.sendall(_encode({"ctl": "error", "error": "journal: %s" % exc}))
                except (ValueError, KeyError, TypeError) as exc:
                    self.errors += 1
                    conn.sendall(_encode({"ctl": "error", "error": "bad message: %s" % exc}))
        except OSError:
            return
        finally:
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
        info = {"port": port, "token": self.token, "pid": os.getpid(), "profile_key": self.journal.profile_key}
        tmp = rundir / "service.json.tmp"
        tmp.write_text(json.dumps(info))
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
