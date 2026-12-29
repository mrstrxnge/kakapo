"""Deterministic proposal service for the Alpha loopback contract (test driver, no model).

Speaks newline-delimited JSON on 127.0.0.1 (see docs/TRANSPORT.md):
  client -> {"ctl":"auth","token":...}                     (must be the first line)
  server -> {"ctl":"hello","offer":{...HandshakeOffer...}}
  client -> {"ctl":"ready","session":S,"generation":G}     (after gate.ConfirmReconciled)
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

    def on_ready(self, session: str, generation: int):
        """Returns the reconcile request (service pulls anything it missed)."""
        self.session = session
        self.generation = generation
        msg = self._header("reconcile", session, generation)
        msg["after_seq"] = self.journal.last_seq
        return [msg]

    def on_world_message(self, obj: dict, session: str | None, generation: int | None):
        """Applies a WorldMessage (observe | replay) and returns messages to send back."""
        kind = obj.get("type")
        if kind == "observe":
            if obj.get("session") is not None:
                self.session = obj["session"]
                self.generation = obj["generation"]
            return self._propose_for(obj)
        if kind == "replay":
            record = obj.get("record")
            if not isinstance(record, dict):
                raise ValueError("replay without record")
            msg = contract.parse_message(json.dumps(record, separators=(",", ":")))
            try:
                outcome = self.journal.apply_world_event(msg)
            except JournalError as exc:
                self.errors += 1
                raise
            out = []
            if msg.kind == "result":
                if self._drop_acks_left > 0:
                    self._drop_acks_left -= 1  # simulated lost ACK: no ack is sent
                else:
                    ack = self._header("ack", msg.session, msg.generation)
                    ack["op"] = msg.op
                    ack["seq"] = msg.seq
                    self.journal.apply_ack(json.dumps(ack, separators=(",", ":")))
                    out.append(ack)
            return out
        raise ValueError("unexpected world message type %r" % kind)

    def _propose_for(self, observe: dict):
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
                line = bytes(buf[:idx])
                del buf[:idx + 1]
                return line
            if len(buf) > MAX_LINE:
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
                        continue
                    if ctl == "ready":
                        for msg in self.on_ready(obj.get("session"), obj.get("generation")):
                            conn.sendall(_encode(msg))
                        continue
                    if ctl == "reconcile" or ctl == "ping":
                        continue
                    if "type" in obj:
                        for msg in self.on_world_message(obj, self.session, self.generation):
                            conn.sendall(_encode(msg))
                        continue
                    conn.sendall(_encode({"ctl": "error", "error": "unknown frame"}))
                except JournalError as exc:
                    self.session = None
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
