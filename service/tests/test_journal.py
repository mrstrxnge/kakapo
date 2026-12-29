"""Tests for the durable life journal (alpha_life/journal.py)."""

from __future__ import annotations

import errno
import json
import os
import select
import subprocess
import sys
import tempfile
import threading
import time
import unittest
from pathlib import Path
from unittest import mock

from alpha_life.contract import ErrorCode, is_valid_id, parse_message
from alpha_life.journal import (
    JournalError,
    JournalLockedError,
    LifeJournal,
    WriterLockError,
)

SERVICE_DIR = Path(__file__).resolve().parents[1]

SNAPSHOT_KEYS = {
    "schema", "profile_key", "locked", "locked_reason", "binding",
    "records", "pending_acks", "sim_ms", "elapsed_ms",
}

CHILD_HOLDER = (
    "import sys\n"
    "sys.path.insert(0, sys.argv[2])\n"
    "from alpha_life.journal import LifeJournal\n"
    "journal = LifeJournal.load(sys.argv[1])\n"
    "print('ready', flush=True)\n"
    "sys.stdin.readline()\n"
    "journal.close()\n"
    "print('closed', flush=True)\n"
)


def tick(seq, from_ms, sim_ms, *, world="w2", revision="r3", line="b1", session="s7", generation=4):
    return parse_message(json.dumps({
        "v": 1, "type": "tick", "session": session, "world": world, "revision": revision,
        "line": line, "generation": generation, "seq": seq, "sim_ms": sim_ms, "from_ms": from_ms,
    }))


def result(seq, from_ms, sim_ms, *, op="o32", status="applied", world="w2", revision="r3",
           line="b1", session="s7", generation=4, base_seq=0, frame="f19"):
    return parse_message(json.dumps({
        "v": 1, "type": "result", "session": session, "world": world, "revision": revision,
        "line": line, "generation": generation, "frame": frame, "op": op, "seq": seq,
        "status": status, "sim_ms": sim_ms, "sensed": {"contact": True, "load": "present"},
        "pose_seq": 81, "base_seq": base_seq, "from_ms": from_ms,
    }))


def progress(seq, from_ms, sim_ms, *, op="o32", world="w2", revision="r3", line="b1",
             session="s7", generation=4):
    return parse_message(json.dumps({
        "v": 1, "type": "progress", "session": session, "world": world, "revision": revision,
        "line": line, "generation": generation, "frame": "f19", "op": op, "seq": seq,
        "sim_ms": sim_ms, "from_ms": from_ms, "pose_seq": 81,
        "sensed": {"contact": True, "load": "present"},
    }))


def ack(seq, op="o32", *, world="w2", revision="r3", line="b1", session="s8", generation=1):
    return parse_message(json.dumps({
        "v": 1, "type": "ack", "session": session, "world": world, "revision": revision,
        "line": line, "generation": generation, "op": op, "seq": seq,
    }))


def accept(seq, from_ms, sim_ms, *, op="o32", base_seq=None, frame="f19", pose_seq=81,
           action=None, world="w2", revision="r3", line="b1", session="s7", generation=4):
    if base_seq is None:
        base_seq = seq - 1
    if action is None:
        action = {"kind": "gehen", "distance_m": 0.4}
    return parse_message(json.dumps({
        "v": 1, "type": "accept", "session": session, "world": world, "revision": revision,
        "line": line, "generation": generation, "seq": seq, "sim_ms": sim_ms,
        "from_ms": from_ms, "op": op, "base_seq": base_seq, "frame": frame,
        "pose_seq": pose_seq, "action": action,
    }))


class JournalTest(unittest.TestCase):
    def setUp(self):
        self._tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self._tmp.cleanup)
        self._journals = []

    def tearDown(self):
        for journal in self._journals:
            journal.close()

    def track(self, journal):
        self._journals.append(journal)
        return journal

    def create(self, name="profile"):
        return self.track(LifeJournal.create(Path(self._tmp.name) / name))

    def load(self, name="profile"):
        return self.track(LifeJournal.load(Path(self._tmp.name) / name))

    # --- (a) fresh profile ---

    def test_fresh_profile_has_only_an_opaque_random_key(self):
        j = self.create("one")
        other = self.create("two")
        self.assertRegex(j.profile_key, r"^[0-9a-f]{32}$")
        self.assertNotEqual(j.profile_key, other.profile_key)
        self.assertIsNone(j.binding)
        self.assertEqual((j.last_seq, j.next_seq, j.sim_ms, j.elapsed_ms), (-1, 0, 0, 0))
        self.assertFalse(j.locked)
        self.assertEqual(j.pending_acks, ())

        text = j.snapshot_path.read_text(encoding="utf-8")
        snap = json.loads(text)
        self.assertEqual(set(snap), SNAPSHOT_KEYS)
        self.assertEqual(snap["schema"], 1)
        self.assertEqual(snap["profile_key"], j.profile_key)
        self.assertFalse(snap["locked"])
        self.assertIsNone(snap["locked_reason"])
        self.assertIsNone(snap["binding"])
        self.assertEqual((snap["records"], snap["sim_ms"], snap["elapsed_ms"]), (0, 0, 0))
        self.assertEqual(snap["pending_acks"], [])
        for forbidden in ("name", "gender", "character"):
            self.assertNotIn(forbidden, text.lower())

        key = j.profile_key
        j.close()
        j = self.load("one")
        self.assertEqual(j.profile_key, key)
        self.assertIsNone(j.binding)
        self.assertEqual(j.last_seq, -1)

    def test_create_never_resets_an_existing_profile(self):
        j = self.create()
        j.apply_world_event(tick(0, 0, 0))
        j.apply_world_event(tick(1, 0, 100))
        j.close()
        with self.assertRaises(JournalError):
            LifeJournal.create(Path(self._tmp.name) / "profile")
        j = self.load()
        self.assertEqual((j.last_seq, j.elapsed_ms, j.sim_ms), (1, 100, 100))

    # --- (b) gap-free order, dedupe, locking ---

    def test_time_accounting_adds_confirmed_intervals_exactly_once(self):
        j = self.create()
        self.assertEqual(j.apply_world_event(tick(0, 0, 0)), "applied")
        self.assertEqual(j.elapsed_ms, 0)
        # The first confirmed interval 0 -> 18200 adds exactly 18200 ms.
        self.assertEqual(j.apply_world_event(tick(1, 0, 18200)), "applied")
        self.assertEqual(j.elapsed_ms, 18200)
        before = j.elapsed_ms
        # Handoff example interval: 18200 -> 18400 adds exactly 200 ms.
        self.assertEqual(j.apply_world_event(tick(2, 18200, 18400)), "applied")
        self.assertEqual(j.elapsed_ms - before, 200)
        self.assertEqual((j.sim_ms, j.last_seq, j.record_count), (18400, 2, 3))
        # A second confirmed event at the same sim_ms adds nothing.
        self.assertEqual(j.apply_world_event(tick(3, 18400, 18400)), "applied")
        self.assertEqual((j.elapsed_ms, j.sim_ms), (18400, 18400))

    def test_offline_time_and_wall_clock_add_nothing(self):
        j = self.create()
        time.sleep(0.05)
        self.assertEqual((j.elapsed_ms, j.sim_ms, j.last_seq), (0, 0, -1))
        j.close()
        time.sleep(0.05)
        j = self.load()
        self.assertEqual((j.elapsed_ms, j.sim_ms, j.last_seq), (0, 0, -1))
        j.apply_world_event(tick(0, 0, 0))
        j.apply_world_event(tick(1, 0, 100))
        j.close()
        time.sleep(0.05)
        j = self.load()
        self.assertEqual((j.elapsed_ms, j.sim_ms, j.record_count), (100, 100, 2))

    def test_duplicate_is_a_noop_and_conflict_locks(self):
        j = self.create()
        j.apply_world_event(tick(0, 0, 0))
        state = j.snapshot()
        self.assertEqual(j.apply_world_event(tick(0, 0, 0)), "duplicate")
        self.assertEqual(j.snapshot(), state)  # no state change at all
        self.assertEqual(j.pending_acks, ())  # ticks never wait for an ack

        with self.assertRaises(JournalError):
            j.apply_world_event(tick(0, 0, 150))
        self.assertTrue(j.locked)
        self.assertEqual((j.last_seq, j.elapsed_ms, j.sim_ms), (0, 0, 0))
        with self.assertRaises(JournalLockedError):
            j.apply_world_event(tick(1, 0, 200))
        with self.assertRaises(JournalLockedError):
            j.reconcile(0)
        j.close()
        j = self.load()
        self.assertTrue(j.locked)
        self.assertEqual((j.last_seq, j.elapsed_ms, j.sim_ms), (0, 0, 0))
        with self.assertRaises(JournalError):
            j.apply_world_event(tick(1, 0, 200))

    def test_gap_locks(self):
        j = self.create()
        with self.assertRaises(JournalError) as ctx:
            j.apply_world_event(tick(1, 0, 100))
        self.assertIn("gap", str(ctx.exception))
        self.assertTrue(j.locked)
        self.assertEqual((j.last_seq, j.elapsed_ms), (-1, 0))

    def test_time_break_locks_and_keeps_state(self):
        j = self.create()
        j.apply_world_event(tick(0, 0, 0))
        j.apply_world_event(tick(1, 0, 100))
        with self.assertRaises(JournalError) as ctx:
            j.apply_world_event(tick(2, 120, 150))  # must start at from_ms == 100
        self.assertIn("time break", str(ctx.exception))
        self.assertTrue(j.locked)
        self.assertEqual((j.last_seq, j.elapsed_ms, j.sim_ms), (1, 100, 100))

    def test_foreign_binding_locks_and_keeps_binding(self):
        j = self.create()
        j.apply_world_event(tick(0, 0, 0))
        with self.assertRaises(JournalError) as ctx:
            j.apply_world_event(tick(1, 0, 100, world="w9"))
        self.assertIn("binding", str(ctx.exception).lower())
        self.assertTrue(j.locked)
        self.assertEqual(j.binding, {"world": "w2", "revision": "r3", "line": "b1"})
        self.assertEqual(j.last_seq, 0)
        # a different line or revision is foreign as well
        for field in ("revision", "line"):
            other = self.create("foreign_" + field)
            other.apply_world_event(tick(0, 0, 0))
            with self.assertRaises(JournalError):
                other.apply_world_event(tick(1, 0, 100, **{field: "x1"}))
            self.assertTrue(other.locked)

    def test_duplicate_compares_full_record_content(self):
        j = self.create()
        j.apply_world_event(tick(0, 0, 0))
        j.apply_world_event(tick(1, 0, 50))
        j.apply_world_event(accept(2, 50, 50, base_seq=1))
        j.apply_world_event(result(3, 50, 250, base_seq=1))
        self.assertEqual(j.apply_world_event(result(3, 50, 250, base_seq=1)), "duplicate")
        with self.assertRaises(JournalError):
            j.apply_world_event(result(3, 50, 250, base_seq=1, status="aborted"))
        self.assertTrue(j.locked)

    def test_invalid_input_does_not_lock_the_journal(self):
        j = self.create()
        with self.assertRaises(JournalError):
            j.apply_world_event('{"v":1,"type":"tick"')
        with self.assertRaises(JournalError):
            j.apply_world_event(ack(0))
        self.assertFalse(j.locked)
        self.assertEqual(j.apply_world_event(tick(0, 0, 0)), "applied")

    def test_stored_records_are_immutable(self):
        j = self.create()
        j.apply_world_event(tick(0, 0, 0))
        msg = tick(1, 0, 100)
        j.apply_world_event(msg)
        msg.sim_ms = 999
        msg.from_ms = 5
        msg.seq = 42
        self.assertEqual((j.elapsed_ms, j.last_seq, j.sim_ms), (100, 1, 100))
        stored = j.record_at(1)
        self.assertEqual((stored.seq, stored.from_ms, stored.sim_ms), (1, 0, 100))
        self.assertEqual(j.snapshot()["elapsed_ms"], 100)

        stored.sim_ms = 12345
        stored.seq = 99
        again = j.record_at(1)
        self.assertEqual((again.seq, again.from_ms, again.sim_ms), (1, 0, 100))
        self.assertEqual((j.elapsed_ms, j.last_seq), (100, 1))

        rec = j.reconcile(0)[0]
        rec.sim_ms = 777
        self.assertEqual([m.sim_ms for m in j.reconcile(0)], [100])
        self.assertEqual(j.elapsed_ms, 100)

        snap = j.snapshot()
        snap["binding"]["world"] = "w9"
        snap["pending_acks"].append(123)
        snap["elapsed_ms"] = 0
        fresh = j.snapshot()
        self.assertEqual(fresh["binding"]["world"], "w2")
        self.assertNotIn(123, fresh["pending_acks"])
        self.assertEqual(fresh["elapsed_ms"], 100)
        binding = j.binding
        binding["world"] = "w9"
        self.assertEqual(j.binding["world"], "w2")

        # nested result payload mutated by the caller is not stored either
        res = result(3, 100, 250, op="o32", base_seq=1)
        j.apply_world_event(accept(2, 100, 100, op="o32", base_seq=1))
        j.apply_world_event(res)
        res.sensed.contact = False
        res.op = "o99"
        res.seq = 7
        got = j.record_at(3)
        self.assertEqual((got.seq, got.op, got.sensed.contact), (3, "o32", True))

    def test_first_record_must_be_zero_tick(self):
        j = self.create("progress_first")
        with self.assertRaises(JournalError) as ctx:
            j.apply_world_event(progress(0, 0, 0))
        self.assertIn("start tick", str(ctx.exception))
        self.assertEqual(ctx.exception.code, ErrorCode.BadValue)
        self.assertTrue(j.locked)
        self.assertEqual((j.last_seq, j.elapsed_ms, j.sim_ms), (-1, 0, 0))
        j.close()
        j = self.load("progress_first")
        self.assertTrue(j.locked)
        self.assertEqual(j.last_seq, -1)

        j = self.create("nonzero_first_tick")
        with self.assertRaises(JournalError) as ctx:
            j.apply_world_event(tick(0, 0, 100))
        self.assertIn("start tick", str(ctx.exception))
        self.assertTrue(j.locked)
        self.assertEqual((j.last_seq, j.elapsed_ms, j.sim_ms), (-1, 0, 0))

        j = self.create("zero_tick_ok")
        self.assertEqual(j.apply_world_event(tick(0, 0, 0)), "applied")
        self.assertEqual((j.last_seq, j.elapsed_ms, j.sim_ms), (0, 0, 0))

    def test_progress_after_result_and_second_result_lock(self):
        j = self.create("progress_then_result")
        j.apply_world_event(tick(0, 0, 0))
        self.assertEqual(j.apply_world_event(accept(1, 0, 0, op="o1", base_seq=0)), "applied")
        self.assertEqual(j.apply_world_event(progress(2, 0, 50, op="o1")), "applied")
        self.assertEqual(j.apply_world_event(progress(3, 50, 100, op="o1")), "applied")
        self.assertEqual(j.apply_world_event(result(4, 100, 200, op="o1")), "applied")
        with self.assertRaises(JournalError) as ctx:
            j.apply_world_event(progress(5, 200, 250, op="o1"))
        self.assertEqual(ctx.exception.code, ErrorCode.ProtocolConflict)
        self.assertTrue(j.locked)
        self.assertEqual((j.last_seq, j.elapsed_ms, j.sim_ms), (4, 200, 200))
        with self.assertRaises(JournalLockedError):
            j.apply_world_event(result(5, 200, 300, op="o2"))

        second = self.create("second_result")
        second.apply_world_event(tick(0, 0, 0))
        second.apply_world_event(accept(1, 0, 0, op="o1", base_seq=0))
        second.apply_world_event(result(2, 0, 100, op="o1"))
        with self.assertRaises(JournalError) as ctx:
            second.apply_world_event(result(3, 100, 200, op="o1"))
        self.assertEqual(ctx.exception.code, ErrorCode.ProtocolConflict)
        self.assertTrue(second.locked)
        self.assertEqual((second.last_seq, second.elapsed_ms), (2, 100))

        # a result without prior progress is fine, and ops are independent
        plain = self.create("plain_result")
        plain.apply_world_event(tick(0, 0, 0))
        plain.apply_world_event(accept(1, 0, 0, op="o1", base_seq=0))
        plain.apply_world_event(result(2, 0, 100, op="o1"))
        plain.apply_world_event(accept(3, 100, 100, op="o2", base_seq=2))
        plain.apply_world_event(result(4, 100, 200, op="o2", base_seq=2))
        self.assertEqual((plain.last_seq, plain.elapsed_ms), (4, 200))

        # replaying the identical result is a duplicate no-op, not a second result
        duplicate = self.create("duplicate_result")
        duplicate.apply_world_event(tick(0, 0, 0))
        duplicate.apply_world_event(accept(1, 0, 0, op="o1", base_seq=0))
        rec = result(2, 0, 100, op="o1")
        duplicate.apply_world_event(rec)
        self.assertEqual(duplicate.apply_world_event(rec), "duplicate")
        self.assertFalse(duplicate.locked)

    # --- (d) acknowledgement ---

    def test_ack_for_and_ack_only_closes_delivery(self):
        j = self.create()
        j.apply_world_event(tick(0, 0, 0))
        j.apply_world_event(accept(1, 0, 0, op="o32", base_seq=0))
        j.apply_world_event(progress(2, 0, 100, op="o32"))
        j.apply_world_event(result(3, 100, 300, op="o32"))
        self.assertEqual(j.ack_for(3), {"world": "w2", "revision": "r3", "line": "b1", "seq": 3, "op": "o32"})
        for seq in (0, 1, 2):
            with self.assertRaises(JournalError) as ctx:
                j.ack_for(seq)  # tick/accept/progress have no delivery to acknowledge
            self.assertEqual(ctx.exception.code, ErrorCode.BadValue)
        self.assertEqual(j.pending_acks, (3,))
        before = j.snapshot()
        # ack after reconnect: new session and generation, same binding
        self.assertEqual(j.apply_ack(ack(3, "o32", session="s8", generation=1)), "closed")
        after = j.snapshot()
        self.assertEqual(after["pending_acks"], [])
        for key in ("records", "sim_ms", "elapsed_ms", "binding", "locked", "profile_key", "schema"):
            self.assertEqual(after[key], before[key], key)
        self.assertEqual(j.apply_ack(ack(3, "o32")), "already_closed")
        self.assertEqual(j.snapshot(), after)
        with self.assertRaises(JournalError):
            j.apply_ack(ack(3, "o99"))
        with self.assertRaises(JournalError):
            j.apply_ack(ack(3, "o32", world="w9"))
        with self.assertRaises(JournalError):
            j.apply_ack(ack(7, "o32"))
        with self.assertRaises(JournalError):
            j.apply_ack(ack(0, "o32"))
        self.assertEqual(j.snapshot(), after)  # rejected acks changed nothing
        j.close()
        j = self.load()
        self.assertEqual(j.pending_acks, ())
        self.assertEqual(j.elapsed_ms, 300)

    def test_ticks_and_progress_never_wait_for_ack(self):
        j = self.create()
        j.apply_world_event(tick(0, 0, 0))
        self.assertEqual(j.pending_acks, ())
        j.apply_world_event(accept(1, 0, 0, op="o1", base_seq=0))
        j.apply_world_event(progress(2, 0, 50, op="o1"))
        self.assertEqual(j.pending_acks, ())
        j.apply_world_event(result(3, 50, 150, op="o1"))
        self.assertEqual(j.pending_acks, (3,))
        j.apply_world_event(tick(4, 150, 200))
        self.assertEqual(j.pending_acks, (3,))
        self.assertEqual(j.snapshot()["pending_acks"], [3])
        j.close()
        j = self.load()
        self.assertEqual(j.pending_acks, (3,))
        self.assertEqual(j.apply_ack(ack(3, "o1")), "closed")
        self.assertEqual(j.pending_acks, ())

    def test_ack_for_and_apply_ack_reject_non_result_records(self):
        j = self.create()
        j.apply_world_event(tick(0, 0, 0))
        j.apply_world_event(accept(1, 0, 0, op="o1", base_seq=0))
        j.apply_world_event(progress(2, 0, 50, op="o1"))
        j.apply_world_event(result(3, 50, 150, op="o1"))
        for seq in (0, 1, 2, -1, 4, "1"):
            with self.assertRaises(JournalError) as ctx:
                j.ack_for(seq)
            self.assertEqual(ctx.exception.code, ErrorCode.BadValue, seq)
        self.assertEqual(j.ack_for(3)["op"], "o1")
        for seq in (0, 1, 2):
            with self.assertRaises(JournalError) as ctx:
                j.apply_ack(ack(seq, "o1"))
            self.assertEqual(ctx.exception.code, ErrorCode.BadValue, seq)
        self.assertEqual(j.pending_acks, (3,))
        self.assertFalse(j.locked)
        self.assertEqual(j.apply_ack(ack(3, "o1")), "closed")

    # --- (e) reconcile ---

    def test_reconcile_returns_missing_and_repeats_open_result_delivery(self):
        j = self.create()
        j.apply_world_event(tick(0, 0, 0))
        j.apply_world_event(tick(1, 0, 100))
        j.apply_world_event(tick(2, 100, 150))
        j.apply_world_event(accept(3, 150, 150, op="o32", base_seq=2))
        j.apply_world_event(result(4, 150, 300, base_seq=2))
        self.assertEqual([m.seq for m in j.reconcile(0)], [1, 2, 3, 4])
        self.assertEqual([m.seq for m in j.reconcile(1)], [2, 3, 4])
        self.assertEqual([m.seq for m in j.reconcile(2)], [3, 4])
        self.assertEqual([m.seq for m in j.reconcile(3)], [4])
        self.assertEqual([m.seq for m in j.reconcile(4)], [4])  # open delivery repeats
        self.assertEqual(j.apply_ack(ack(4, "o32")), "closed")
        self.assertEqual(j.reconcile(4), [])
        self.assertEqual([m.seq for m in j.reconcile(3)], [4])
        self.assertEqual([m.seq for m in j.reconcile(2)], [3, 4])
        self.assertEqual([m.seq for m in j.reconcile(1)], [2, 3, 4])
        self.assertEqual([m.seq for m in j.reconcile(0)], [1, 2, 3, 4])
        rec = j.reconcile(3)[0]
        self.assertEqual((rec.type, rec.seq, rec.status, rec.op), ("result", 4, "applied", "o32"))

    def test_lost_ack_reconcile_replays_unacked_result_after_later_ticks(self):
        j = self.create()
        j.apply_world_event(tick(0, 0, 0))
        j.apply_world_event(accept(1, 0, 0, op="o1", base_seq=0))
        j.apply_world_event(result(2, 0, 100, op="o1"))
        j.apply_world_event(tick(3, 100, 200))
        self.assertEqual(j.pending_acks, (2,))
        self.assertEqual([m.seq for m in j.reconcile(3)], [2])
        self.assertEqual([m.seq for m in j.reconcile(2)], [3, 2])
        self.assertEqual([m.seq for m in j.reconcile(1)], [2, 3])
        self.assertEqual([m.seq for m in j.reconcile(0)], [1, 2, 3])
        self.assertEqual([m.seq for m in j.reconcile(3)], [2])  # stable replay
        replay = j.reconcile(3)[0]
        self.assertEqual(
            (replay.type, replay.seq, replay.status, replay.op),
            ("result", 2, "applied", "o1"),
        )
        self.assertEqual(j.apply_ack(ack(2, "o1")), "closed")
        self.assertEqual([m.seq for m in j.reconcile(3)], [])
        self.assertEqual([m.seq for m in j.reconcile(2)], [3])
        self.assertEqual([m.seq for m in j.reconcile(1)], [2, 3])
        self.assertEqual([m.seq for m in j.reconcile(0)], [1, 2, 3])
        # ticking on does not create any new pending ack
        j.apply_world_event(tick(4, 200, 250))
        self.assertEqual(j.pending_acks, ())
        self.assertEqual([m.seq for m in j.reconcile(4)], [])

        # every unacked result at or before after_seq is replayed, in seq order
        multiple = self.create("multi")
        multiple.apply_world_event(tick(0, 0, 0))
        multiple.apply_world_event(accept(1, 0, 0, op="o1", base_seq=0))
        multiple.apply_world_event(result(2, 0, 100, op="o1"))
        multiple.apply_world_event(accept(3, 100, 100, op="o2", base_seq=2))
        multiple.apply_world_event(result(4, 100, 150, op="o2", base_seq=2))
        multiple.apply_world_event(tick(5, 150, 200))
        self.assertEqual(multiple.pending_acks, (2, 4))
        self.assertEqual([m.seq for m in multiple.reconcile(5)], [2, 4])
        self.assertEqual([m.seq for m in multiple.reconcile(4)], [5, 2, 4])
        self.assertEqual([m.seq for m in multiple.reconcile(0)], [1, 2, 3, 4, 5])
        self.assertEqual(multiple.apply_ack(ack(2, "o1")), "closed")
        self.assertEqual([m.seq for m in multiple.reconcile(5)], [4])
        self.assertEqual([m.seq for m in multiple.reconcile(0)], [1, 2, 3, 4, 5])

    def test_reconcile_ahead_of_journal_errors_and_locks(self):
        j = self.create()
        with self.assertRaises(JournalError) as ctx:
            j.reconcile(0)  # nothing processed yet
        self.assertIn("ahead", str(ctx.exception))
        self.assertTrue(j.locked)
        self.assertEqual(j.last_seq, -1)

        fresh = self.create("ahead")
        fresh.apply_world_event(tick(0, 0, 0))
        fresh.apply_world_event(tick(1, 0, 100))
        with self.assertRaises(JournalError):
            fresh.reconcile(3)
        self.assertTrue(fresh.locked)
        with self.assertRaises(JournalLockedError):
            fresh.apply_world_event(tick(2, 100, 200))

    # --- (f) persistence and corruption recovery ---

    def test_corrupt_snapshot_restores_last_intact_version_and_locks(self):
        j = self.create()
        j.apply_world_event(tick(0, 0, 0))
        j.apply_world_event(tick(1, 0, 250))
        key = j.profile_key
        j.close()
        self.assertTrue(j.backup_path.exists())
        j.snapshot_path.write_text("{ not json", encoding="utf-8")
        j = self.load()
        self.assertTrue(j.locked)
        self.assertEqual(j.profile_key, key)
        self.assertEqual((j.last_seq, j.sim_ms, j.elapsed_ms), (1, 250, 250))
        self.assertEqual(j.pending_acks, ())  # ticks never wait for an ack
        self.assertIn("profile.json", j.lock_reason)
        with self.assertRaises(JournalLockedError):
            j.apply_world_event(tick(2, 250, 300))
        j.close()
        j = self.load()
        self.assertTrue(j.locked)
        self.assertEqual((j.last_seq, j.elapsed_ms), (1, 250))

    def test_snapshot_behind_journal_catches_up_without_locking(self):
        j = self.create()
        j.apply_world_event(tick(0, 0, 0))
        j.apply_world_event(tick(1, 0, 250))
        old_backup = j.backup_path.read_bytes()  # snapshot of the state after 1 record
        j.close()
        j.snapshot_path.write_bytes(old_backup)  # crash after journal append, before snapshot replace
        j = self.load()
        self.assertFalse(j.locked)
        self.assertEqual((j.last_seq, j.sim_ms, j.elapsed_ms), (1, 250, 250))
        self.assertEqual(j.pending_acks, ())
        self.assertEqual(j.apply_world_event(tick(2, 250, 300)), "applied")

    def test_snapshot_behind_journal_recovers_only_result_deliveries(self):
        j = self.create()
        j.apply_world_event(tick(0, 0, 0))
        j.apply_world_event(accept(1, 0, 0, op="o1", base_seq=0))
        j.apply_world_event(result(2, 0, 100, op="o1"))
        stale = j.backup_path.read_bytes()  # snapshot of the state after the accept
        j.apply_world_event(tick(3, 100, 200))
        j.close()
        j.snapshot_path.write_bytes(stale)  # crash after journal append, before snapshot replace
        j = self.load()
        self.assertFalse(j.locked)
        self.assertEqual((j.last_seq, j.sim_ms, j.elapsed_ms), (3, 200, 200))
        self.assertEqual(j.pending_acks, (2,))
        self.assertEqual(j.apply_ack(ack(2, "o1")), "closed")
        self.assertEqual(j.pending_acks, ())

    def test_unreadable_profile_or_journal_is_never_reset_to_empty(self):
        j = self.create("noprofile")
        j.close()
        j.snapshot_path.write_text("garbage", encoding="utf-8")
        j.backup_path.write_text("garbage", encoding="utf-8")
        with self.assertRaises(JournalError):
            LifeJournal.load(Path(self._tmp.name) / "noprofile")

        j = self.create("nojournal")
        j.apply_world_event(tick(0, 0, 0))
        j.close()
        j.journal_path.unlink()
        with self.assertRaises(JournalError):
            LifeJournal.load(Path(self._tmp.name) / "nojournal")

    def test_torn_journal_tail_is_discarded_and_writes_continue(self):
        j = self.create()
        j.apply_world_event(tick(0, 0, 0))
        j.close()
        with open(j.journal_path, "ab") as fh:
            fh.write(b'{"v":1,"type":"tick","session":"s7"')
        j = self.load()
        self.assertFalse(j.locked)
        self.assertEqual((j.last_seq, j.elapsed_ms, j.sim_ms), (0, 0, 0))
        self.assertEqual(j.apply_world_event(tick(1, 0, 200)), "applied")
        j.close()
        j = self.load()
        self.assertEqual((j.last_seq, j.elapsed_ms), (1, 200))
        lines = j.journal_path.read_text(encoding="utf-8").splitlines()
        self.assertEqual(len(lines), 2)

    def test_corrupt_journal_line_keeps_intact_prefix_and_locks(self):
        j = self.create()
        j.apply_world_event(tick(0, 0, 0))
        j.apply_world_event(tick(1, 0, 200))
        j.close()
        with open(j.journal_path, "ab") as fh:
            fh.write(b'{"not":"a world event"}\n')
        j = self.load()
        self.assertTrue(j.locked)
        self.assertEqual((j.last_seq, j.elapsed_ms, j.sim_ms), (1, 200, 200))
        self.assertIn("journal line 3", j.lock_reason)
        with self.assertRaises(JournalLockedError):
            j.apply_world_event(tick(2, 200, 300))

    def test_snapshot_rotation_keeps_previous_intact_snapshot(self):
        j = self.create()
        j.apply_world_event(tick(0, 0, 0))
        j.apply_world_event(tick(1, 0, 100))
        j.apply_world_event(tick(2, 100, 250))
        snap = json.loads(j.snapshot_path.read_text(encoding="utf-8"))
        bak = json.loads(j.backup_path.read_text(encoding="utf-8"))
        self.assertEqual((snap["records"], snap["elapsed_ms"]), (3, 250))
        self.assertEqual((bak["records"], bak["elapsed_ms"]), (2, 100))
        self.assertEqual(bak["profile_key"], j.profile_key)

    # --- (g) single writer ---

    def test_single_writer_lock(self):
        j = self.create()
        with self.assertRaises(WriterLockError) as ctx:
            LifeJournal.load(Path(self._tmp.name) / "profile")
        self.assertIn("lock", str(ctx.exception).lower())
        with self.assertRaises(WriterLockError):
            LifeJournal.create(Path(self._tmp.name) / "profile")
        self.assertEqual(j.apply_world_event(tick(0, 0, 0)), "applied")  # first writer still works
        j.close()
        j2 = self.load()
        self.assertEqual(j2.last_seq, 0)
        j2.close()
        j3 = self.load()
        self.assertEqual(j3.last_seq, 0)

    # --- (h) closed writer, ownership registry, serialization ---

    def test_closed_writer_is_terminal_and_writes_nothing(self):
        j = self.create()
        j.apply_world_event(tick(0, 0, 0))
        j.apply_world_event(accept(1, 0, 0, base_seq=0))
        j.apply_world_event(result(2, 0, 100))
        j.close()
        j.close()  # idempotent
        state = j.snapshot()
        journal_bytes = j.journal_path.read_bytes()
        snap_bytes = j.snapshot_path.read_bytes()
        with self.assertRaises(JournalLockedError) as ctx:
            j.apply_world_event(tick(3, 100, 200))
        self.assertIn("closed", str(ctx.exception).lower())
        with self.assertRaises(JournalLockedError) as ctx:
            j.apply_ack(ack(2, "o32"))
        self.assertIn("closed", str(ctx.exception).lower())
        with self.assertRaises(JournalLockedError):
            j.reconcile(2)  # must not persist a lock after close
        self.assertEqual(j.snapshot(), state)
        self.assertEqual((j.last_seq, j.elapsed_ms, j.pending_acks), (2, 100, (2,)))
        self.assertEqual(j.journal_path.read_bytes(), journal_bytes)
        self.assertEqual(j.snapshot_path.read_bytes(), snap_bytes)

    def test_context_manager_exit_is_terminal_and_reopen_works(self):
        root = Path(self._tmp.name) / "ctx"
        seed = LifeJournal.create(root)
        seed.close()
        with LifeJournal.open(root) as j:
            j.apply_world_event(tick(0, 0, 0))
        with self.assertRaises(JournalLockedError):
            j.apply_world_event(tick(1, 0, 100))
        with self.assertRaises(JournalLockedError):
            j.apply_ack(ack(0, "o1"))
        self.assertEqual((j.last_seq, j.record_count), (0, 1))

        # a new instance in the same process may open the closed profile
        j2 = self.load("ctx")
        self.assertEqual((j2.last_seq, j2.record_count), (0, 1))
        j2.apply_world_event(tick(1, 0, 100))
        j2.close()
        j3 = LifeJournal.open(root)
        self.track(j3)
        self.assertEqual((j3.last_seq, j3.elapsed_ms), (1, 100))
        self.assertFalse(j3.locked)

    def test_reopen_after_close_works(self):
        j = self.create("reopen")
        j.apply_world_event(tick(0, 0, 0))
        j.close()
        j = self.load("reopen")
        j.apply_world_event(tick(1, 0, 100))
        j.close()
        j = LifeJournal.open(Path(self._tmp.name) / "reopen")
        self.track(j)
        self.assertEqual((j.last_seq, j.elapsed_ms), (1, 100))
        self.assertFalse(j.locked)
        j.apply_world_event(tick(2, 100, 150))
        self.assertEqual(j.elapsed_ms, 150)

    def test_second_in_process_writer_raises(self):
        root = Path(self._tmp.name) / "owned"
        j = LifeJournal.create(root)
        attempts = (
            lambda: LifeJournal.load(root),
            lambda: LifeJournal.open(root),
            lambda: LifeJournal.create(root),
            lambda: LifeJournal.load(root / "."),
        )
        for attempt in attempts:
            with self.assertRaises(WriterLockError):
                attempt()
        self.assertEqual(j.apply_world_event(tick(0, 0, 0)), "applied")  # owner still works
        j.close()
        j2 = LifeJournal.load(root)
        self.track(j2)
        self.assertEqual(j2.last_seq, 0)

    def _spawn_holder(self, root):
        proc = subprocess.Popen(
            [sys.executable, "-c", CHILD_HOLDER, str(root), str(SERVICE_DIR)],
            stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
            text=True,
        )

        def reap():
            if proc.poll() is None:
                proc.kill()
            try:
                proc.wait(timeout=5)
            except Exception:
                pass
            for stream in (proc.stdin, proc.stdout, proc.stderr):
                try:
                    stream.close()
                except Exception:
                    pass

        self.addCleanup(reap)
        ready, _, _ = select.select([proc.stdout], [], [], 15)
        if not ready:
            reap()
            self.fail("child writer did not become ready in time")
        line = proc.stdout.readline().strip()
        if line != "ready":
            reap()
            self.fail(f"child writer failed to start: {line!r}")
        return proc

    def test_two_process_writer_lock(self):
        root = Path(self._tmp.name) / "crossproc"
        LifeJournal.create(root).close()
        holder = self._spawn_holder(root)
        with self.assertRaises(WriterLockError):
            LifeJournal.load(root)
        with self.assertRaises(WriterLockError):
            LifeJournal.open(root)
        holder.stdin.write("\n")
        holder.stdin.flush()
        holder.wait(timeout=10)
        self.assertEqual(holder.returncode, 0)
        self.assertEqual(holder.stdout.readline().strip(), "closed")
        j = self.load("crossproc")
        self.assertEqual(j.last_seq, -1)
        self.assertEqual(j.apply_world_event(tick(0, 0, 0)), "applied")

    def test_concurrent_applies_are_serialized(self):
        j = self.create("threads")
        msg = tick(0, 0, 0)
        outcomes = []
        errors = []
        barrier = threading.Barrier(2)

        def worker():
            barrier.wait()
            try:
                outcomes.append(j.apply_world_event(msg))
            except Exception as exc:  # pragma: no cover - failure path
                errors.append(exc)

        threads = [threading.Thread(target=worker) for _ in range(2)]
        for thread in threads:
            thread.start()
        for thread in threads:
            thread.join(timeout=10)
        self.assertEqual(errors, [])
        self.assertEqual(sorted(outcomes), ["applied", "duplicate"])
        self.assertEqual(j.record_count, 1)
        self.assertFalse(j.locked)


class _JournalCase(unittest.TestCase):
    def setUp(self):
        self._tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self._tmp.cleanup)
        self._journals = []

    def tearDown(self):
        for journal in self._journals:
            journal.close()

    def track(self, journal):
        self._journals.append(journal)
        return journal

    def root(self, name="profile"):
        return Path(self._tmp.name) / name

    def create(self, name="profile"):
        return self.track(LifeJournal.create(self.root(name)))

    def load(self, name="profile"):
        return self.track(LifeJournal.load(self.root(name)))


class AcceptJournalTests(_JournalCase):
    def test_accept_reservation_is_recorded_in_snapshot_and_time_is_counted(self):
        j = self.create()
        self.assertEqual(j.apply_world_event(tick(0, 0, 0)), "applied")
        action = {"kind": "schauen", "yaw_deg": -35.0, "pitch_deg": 12.5}
        self.assertEqual(
            j.apply_world_event(
                accept(1, 0, 250, op="o1", base_seq=0, frame="f19", pose_seq=81, action=action)
            ),
            "applied",
        )
        self.assertEqual((j.elapsed_ms, j.sim_ms, j.last_seq), (250, 250, 1))
        reservation = {
            "base_seq": 0,
            "action": action,
            "frame": "f19",
            "pose_seq": 81,
            "reserved_seq": 1,
            "result_seq": None,
            "status": "open",
        }
        self.assertEqual(j.snapshot()["ops"], {"o1": reservation})
        self.assertEqual(j.ops, {"o1": reservation})
        disk = json.loads(j.snapshot_path.read_text(encoding="utf-8"))
        self.assertEqual(disk["schema"], 1)
        self.assertEqual(disk["ops"], {"o1": reservation})

        # The returned ops copy is immutable from the caller's point of view.
        ops = j.ops
        ops["o1"]["status"] = "tampered"
        self.assertEqual(j.ops["o1"]["status"], "open")

        # progress keeps the accepted op open; the result closes it.
        self.assertEqual(j.apply_world_event(progress(2, 250, 300, op="o1")), "applied")
        self.assertEqual(j.ops["o1"]["status"], "open")
        self.assertEqual(j.ops["o1"]["reserved_seq"], 1)
        self.assertEqual(j.apply_world_event(result(3, 300, 400, op="o1")), "applied")
        self.assertEqual(j.ops["o1"]["status"], "done")
        self.assertEqual(j.ops["o1"]["result_seq"], 3)
        self.assertEqual(j.ops["o1"]["reserved_seq"], 1)
        self.assertEqual(j.ops["o1"]["action"], action)
        self.assertEqual((j.elapsed_ms, j.pending_acks), (400, (3,)))

        j.close()
        j = self.load()
        self.assertFalse(j.locked)
        self.assertEqual(j.ops["o1"], {
            "base_seq": 0, "action": action, "frame": "f19", "pose_seq": 81,
            "reserved_seq": 1, "result_seq": 3, "status": "done",
        })
        self.assertEqual((j.last_seq, j.elapsed_ms, j.pending_acks), (3, 400, (3,)))

    def test_replay_only_keeps_requested_snapshot_checkpoints(self):
        # The old implementation retained a deep copy of all operations at every
        # record, making a long cold restart quadratic in memory.
        j = self.create()
        j.apply_world_event(tick(0, 0, 0))
        for i in range(24):
            base = 2*i
            op = f"o{i}"
            j.apply_world_event(accept(base+1, i*100, i*100, op=op, base_seq=base))
            j.apply_world_event(result(base+2, i*100, (i+1)*100, op=op, base_seq=base))
        before = j.snapshot()
        j.close()
        original_replay = LifeJournal._replay_journal
        def checked_replay(instance, checkpoints):
            history, corruption = original_replay(instance, checkpoints)
            self.assertEqual(len(checkpoints), 2)
            self.assertEqual(set(history), checkpoints)
            self.assertIsNone(corruption)
            return history, corruption
        with mock.patch.object(LifeJournal, "_replay_journal", autospec=True,
                               side_effect=checked_replay):
            j = self.load()
        self.assertEqual(j.snapshot(), before)
        self.assertFalse(j.locked)

    def test_duplicate_accept_same_seq_identical_is_noop_and_new_seq_locks(self):
        j = self.create()
        j.apply_world_event(tick(0, 0, 0))
        first = accept(1, 0, 100, op="o1", base_seq=0)
        self.assertEqual(j.apply_world_event(first), "applied")
        state = j.snapshot()
        journal_bytes = j.journal_path.read_bytes()

        # Exact redelivery (same seq, identical canonical content) is a no-op.
        self.assertEqual(j.apply_world_event(first), "duplicate")
        self.assertEqual(j.snapshot(), state)
        self.assertEqual(j.journal_path.read_bytes(), journal_bytes)
        self.assertEqual((j.record_count, j.elapsed_ms, j.sim_ms), (2, 100, 100))
        self.assertFalse(j.locked)

        # The same op at a later seq is not a duplicate: an op is accepted once.
        repeat = accept(2, 100, 200, op="o1", base_seq=0)
        with self.assertRaises(JournalError) as ctx:
            j.apply_world_event(repeat)
        self.assertEqual(ctx.exception.code, ErrorCode.ProtocolConflict)
        self.assertTrue(j.locked)
        self.assertEqual((j.record_count, j.elapsed_ms, j.sim_ms), (2, 100, 100))
        self.assertEqual(j.ops["o1"]["reserved_seq"], 1)
        j.close()
        j = self.load()
        self.assertTrue(j.locked)
        self.assertEqual(j.ops["o1"]["reserved_seq"], 1)

    def test_duplicate_accept_different_content_locks(self):
        base = {"op": "o1", "base_seq": 0, "frame": "f19", "pose_seq": 81,
                "action": {"kind": "gehen", "distance_m": 0.4}}
        variants = [
            {"action": {"kind": "gehen", "distance_m": 0.9}},
            {"base_seq": 1},
            {"frame": "f20"},
            {"pose_seq": 82},
        ]
        for idx, change in enumerate(variants):
            with self.subTest(change=change):
                j = self.create(f"conflict{idx}")
                j.apply_world_event(tick(0, 0, 0))
                self.assertEqual(j.apply_world_event(accept(1, 0, 100, **base)), "applied")
                changed = dict(base, **change)
                with self.assertRaises(JournalError) as ctx:
                    j.apply_world_event(accept(2, 100, 200, **changed))
                self.assertEqual(ctx.exception.code, ErrorCode.ProtocolConflict)
                self.assertTrue(j.locked)
                self.assertEqual((j.last_seq, j.elapsed_ms, j.record_count), (1, 100, 2))
                self.assertEqual(j.ops["o1"]["base_seq"], 0)
                j.close()
                j = self.load(f"conflict{idx}")
                self.assertTrue(j.locked)
                with self.assertRaises(JournalLockedError):
                    j.apply_world_event(tick(2, 100, 200))

    def test_accept_after_result_locks(self):
        j = self.create("accept_after_result")
        j.apply_world_event(tick(0, 0, 0))
        j.apply_world_event(accept(1, 0, 100, op="o1", base_seq=0))
        j.apply_world_event(result(2, 100, 200, op="o1"))
        with self.assertRaises(JournalError) as ctx:
            j.apply_world_event(accept(3, 200, 300, op="o1", base_seq=0))
        self.assertEqual(ctx.exception.code, ErrorCode.ProtocolConflict)
        self.assertTrue(j.locked)
        self.assertEqual((j.last_seq, j.elapsed_ms), (2, 200))
        self.assertTrue(j.ops["o1"]["result_seq"] == 2)
        j.close()
        j = self.load("accept_after_result")
        self.assertTrue(j.locked)
        with self.assertRaises(JournalLockedError):
            j.apply_world_event(accept(3, 200, 300, op="o1", base_seq=0))

        # result without a prior accept now locks immediately
        other = self.create("result_then_accept")
        other.apply_world_event(tick(0, 0, 0))
        with self.assertRaises(JournalError) as ctx:
            other.apply_world_event(result(1, 0, 100, op="o1"))
        self.assertEqual(ctx.exception.code, ErrorCode.ProtocolConflict)
        self.assertTrue(other.locked)
        self.assertEqual((other.last_seq, other.elapsed_ms), (0, 0))
        with self.assertRaises(JournalError):
            other.apply_world_event(accept(2, 100, 200, op="o1", base_seq=0))

    def test_progress_and_result_without_accept_lock(self):
        j = self.create("progress_without_accept")
        j.apply_world_event(tick(0, 0, 0))
        with self.assertRaises(JournalError) as ctx:
            j.apply_world_event(progress(1, 0, 50, op="o1"))
        self.assertEqual(ctx.exception.code, ErrorCode.ProtocolConflict)
        self.assertTrue(j.locked)
        self.assertEqual((j.last_seq, j.elapsed_ms), (0, 0))
        self.assertEqual(j.ops, {})
        j.close()
        j = self.load("progress_without_accept")
        self.assertTrue(j.locked)
        self.assertEqual(j.last_seq, 0)

        other = self.create("result_without_accept")
        other.apply_world_event(tick(0, 0, 0))
        with self.assertRaises(JournalError) as ctx:
            other.apply_world_event(result(1, 0, 100, op="o1"))
        self.assertEqual(ctx.exception.code, ErrorCode.ProtocolConflict)
        self.assertTrue(other.locked)
        self.assertEqual((other.last_seq, other.elapsed_ms), (0, 0))
        self.assertEqual(other.ops, {})
        other.close()
        other = self.load("result_without_accept")
        self.assertTrue(other.locked)
        self.assertEqual(other.last_seq, 0)

        # A result for a different op while another op is open also locks.
        third = self.create("result_other_op")
        third.apply_world_event(tick(0, 0, 0))
        third.apply_world_event(accept(1, 0, 0, op="o1", base_seq=0))
        with self.assertRaises(JournalError) as ctx:
            third.apply_world_event(result(2, 0, 100, op="o2"))
        self.assertEqual(ctx.exception.code, ErrorCode.ProtocolConflict)
        self.assertTrue(third.locked)
        self.assertEqual((third.last_seq, third.elapsed_ms), (1, 0))
        self.assertEqual(list(third.ops), ["o1"])
        self.assertIsNone(third.ops["o1"]["result_seq"])
        third.close()
        third = self.load("result_other_op")
        self.assertTrue(third.locked)
        self.assertEqual(list(third.ops), ["o1"])

    def test_accept_as_first_record_still_requires_start_tick(self):
        j = self.create()
        with self.assertRaises(JournalError):
            j.apply_world_event(accept(1, 0, 100, op="o1", base_seq=0))
        self.assertTrue(j.locked)
        self.assertIn("gap", j.lock_reason)
        self.assertEqual(j.last_seq, -1)

    def test_accept_time_break_locks_before_reservation(self):
        j = self.create()
        j.apply_world_event(tick(0, 0, 0))
        j.apply_world_event(accept(1, 0, 100, op="o1", base_seq=0))
        with self.assertRaises(JournalError) as ctx:
            j.apply_world_event(accept(2, 150, 200, op="o2", base_seq=1))
        self.assertIn("time break", str(ctx.exception))
        self.assertTrue(j.locked)
        self.assertNotIn("o2", j.ops)
        self.assertEqual((j.last_seq, j.elapsed_ms), (1, 100))

    def test_legacy_snapshot_without_ops_is_enriched_from_journal_replay(self):
        j = self.create("legacy_ops")
        j.apply_world_event(tick(0, 0, 0))
        j.apply_world_event(accept(1, 0, 100, op="o1", base_seq=0))
        j.close()
        for path in (j.snapshot_path, j.backup_path):
            if path.exists():
                snap = json.loads(path.read_text(encoding="utf-8"))
                snap.pop("ops", None)
                path.write_text(json.dumps(snap, indent=2, sort_keys=True) + "\n",
                                encoding="utf-8")
        j = self.load("legacy_ops")
        self.assertFalse(j.locked)
        self.assertEqual(j.ops["o1"]["reserved_seq"], 1)
        self.assertEqual(j.ops["o1"]["action"], {"kind": "gehen", "distance_m": 0.4})
        disk = json.loads(j.snapshot_path.read_text(encoding="utf-8"))
        self.assertEqual(disk["ops"]["o1"]["reserved_seq"], 1)


class ProfileIdentityTests(_JournalCase):
    def test_fresh_create_writes_immutable_profile_id(self):
        j = self.create()
        path = j.profile_id_path
        self.assertEqual(path, j.root / "profile.id")
        self.assertEqual(path.read_text(encoding="utf-8"), j.profile_key + "\n")
        self.assertTrue(is_valid_id(j.profile_key))
        snap = json.loads(j.snapshot_path.read_text(encoding="utf-8"))
        self.assertEqual(snap["profile_key"], j.profile_key)
        before = path.read_bytes()

        j.apply_world_event(tick(0, 0, 0))
        j.close()
        self.assertEqual(path.read_bytes(), before)
        j = self.load()
        self.assertFalse(j.locked)
        j.apply_world_event(tick(1, 0, 100))
        j.close()
        self.assertEqual(path.read_bytes(), before)
        j = self.load()
        self.assertFalse(j.locked)
        self.assertEqual({p.name for p in j.root.iterdir()} >= {"profile.id", "journal.jsonl"},
                         True)

    def test_profile_id_mismatch_with_snapshot_locks_and_persists(self):
        j = self.create()
        original = j.profile_key
        j.apply_world_event(tick(0, 0, 0))
        j.close()
        other_key = "deadbeefdeadbeefdeadbeefdeadbeef"
        self.assertNotEqual(other_key, original)
        j.profile_id_path.write_text(other_key + "\n", encoding="utf-8")
        j = self.load()
        self.assertTrue(j.locked)
        self.assertIn("profile identity", j.lock_reason.lower())
        self.assertIn("profile.id", j.lock_reason)
        snap = json.loads(j.snapshot_path.read_text(encoding="utf-8"))
        self.assertTrue(snap["locked"])
        self.assertIn("profile identity", snap["locked_reason"].lower())
        self.assertEqual(j.profile_id_path.read_text(encoding="utf-8"), other_key + "\n")
        with self.assertRaises(JournalLockedError):
            j.apply_world_event(tick(1, 0, 100))
        j.close()
        j = self.load()
        self.assertTrue(j.locked)
        self.assertIn("profile identity", j.lock_reason.lower())
        with self.assertRaises(JournalLockedError):
            j.apply_world_event(tick(1, 0, 100))

    def test_missing_profile_id_on_existing_profile_locks_without_adopting(self):
        j = self.create()
        j.apply_world_event(tick(0, 0, 0))
        j.close()
        j.profile_id_path.unlink()
        j = self.load()
        self.assertTrue(j.locked)
        self.assertIn("profile identity", j.lock_reason.lower())
        self.assertIn("profile.id", j.lock_reason)
        self.assertFalse(j.profile_id_path.exists())  # never adopt snapshot key as profile.id
        snap = json.loads(j.snapshot_path.read_text(encoding="utf-8"))
        self.assertTrue(snap["locked"])
        self.assertIn("profile identity", snap["locked_reason"].lower())
        self.assertEqual(snap["profile_key"], j.profile_key)
        with self.assertRaises(JournalLockedError):
            j.apply_world_event(tick(1, 0, 100))
        j.close()
        j = self.load()
        self.assertTrue(j.locked)
        self.assertIn("profile identity", j.lock_reason.lower())

    def test_tampered_or_malformed_profile_id_locks_and_persists(self):
        payloads = [
            b"",
            b"\n",
            b"bad key\n",
            b"abc",                     # missing trailing newline
            b"abc\nextra\n",            # more than one line
            b"\xff\xfe\n",              # not UTF-8
            ("x" * 33 + "\n").encode("ascii"),  # too long for an id
        ]
        for idx, payload in enumerate(payloads):
            with self.subTest(payload=payload):
                name = f"tampered{idx}"
                j = self.create(name)
                j.apply_world_event(tick(0, 0, 0))
                j.close()
                j.profile_id_path.write_bytes(payload)
                j = self.load(name)
                self.assertTrue(j.locked)
                self.assertIn("profile identity", j.lock_reason.lower())
                self.assertEqual(j.profile_id_path.read_bytes(), payload)
                snap = json.loads(j.snapshot_path.read_text(encoding="utf-8"))
                self.assertTrue(snap["locked"])
                self.assertIn("profile identity", snap["locked_reason"].lower())
                with self.assertRaises(JournalLockedError):
                    j.apply_world_event(tick(1, 0, 100))
                j.close()
                j = self.load(name)
                self.assertTrue(j.locked)

    def test_tampered_snapshot_profile_key_locks(self):
        for idx, key in enumerate(("bad key", "", "other_snapshot_key")):
            with self.subTest(key=key):
                name = f"snapkey{idx}"
                j = self.create(name)
                j.apply_world_event(tick(0, 0, 0))
                j.close()
                snap = json.loads(j.snapshot_path.read_text(encoding="utf-8"))
                snap["profile_key"] = key
                j.snapshot_path.write_text(json.dumps(snap, indent=2, sort_keys=True) + "\n",
                                           encoding="utf-8")
                j = self.load(name)
                self.assertTrue(j.locked)
                self.assertIn("profile identity", j.lock_reason.lower())
                persisted = json.loads(j.snapshot_path.read_text(encoding="utf-8"))
                self.assertTrue(persisted["locked"])
                self.assertIn("profile identity", persisted["locked_reason"].lower())
                with self.assertRaises(JournalLockedError):
                    j.apply_world_event(tick(1, 0, 100))

    def test_create_refuses_a_profile_with_only_profile_id(self):
        root = self.root("idonly")
        root.mkdir(parents=True)
        (root / "profile.id").write_text("abc\n", encoding="utf-8")
        with self.assertRaises(JournalError):
            LifeJournal.create(root)


class WriteFailureTests(_JournalCase):
    def test_journal_write_oserror_rolls_back_without_partial_line_and_retry_succeeds(self):
        j = self.create()
        j.apply_world_event(tick(0, 0, 0))
        before_bytes = j.journal_path.read_bytes()
        before_state = j.snapshot()
        real_write = os.write
        calls = [0]

        def flaky_write(fd, data):
            calls[0] += 1
            if calls[0] == 1:
                raise OSError(errno.ENOSPC, "No space left on device")
            return real_write(fd, data)

        with mock.patch("alpha_life.journal.os.write", side_effect=flaky_write):
            with self.assertRaises(JournalError):
                j.apply_world_event(tick(1, 0, 100))
        self.assertEqual(calls[0], 1)
        self.assertFalse(j.locked)
        self.assertEqual(j.snapshot(), before_state)
        self.assertEqual((j.last_seq, j.elapsed_ms, j.record_count), (0, 0, 1))
        self.assertEqual(j.journal_path.read_bytes(), before_bytes)

        # Retry after the fault succeeds and persists normally.
        self.assertEqual(j.apply_world_event(tick(1, 0, 100)), "applied")
        self.assertEqual((j.last_seq, j.elapsed_ms), (1, 100))
        j.close()
        j = self.load()
        self.assertFalse(j.locked)
        self.assertEqual((j.last_seq, j.elapsed_ms, j.record_count), (1, 100, 2))

    def test_journal_partial_write_oserror_truncates_partial_line(self):
        j = self.create()
        j.apply_world_event(tick(0, 0, 0))
        before_bytes = j.journal_path.read_bytes()
        before_state = j.snapshot()
        real_write = os.write
        calls = [0]

        def partial_then_fail(fd, data):
            calls[0] += 1
            if calls[0] == 1:
                return real_write(fd, bytes(data)[:7])
            raise OSError(errno.ENOSPC, "No space left on device")

        with mock.patch("alpha_life.journal.os.write", side_effect=partial_then_fail):
            with self.assertRaises(JournalError):
                j.apply_world_event(tick(1, 0, 100))
        self.assertEqual(calls[0], 2)
        self.assertFalse(j.locked)
        self.assertEqual(j.snapshot(), before_state)
        self.assertEqual(j.journal_path.read_bytes(), before_bytes)
        self.assertEqual(len(j.journal_path.read_bytes().splitlines()), 1)
        self.assertEqual(j.apply_world_event(tick(1, 0, 100)), "applied")
        j.close()
        j = self.load()
        self.assertEqual((j.last_seq, j.elapsed_ms), (1, 100))

    def test_journal_fsync_oserror_rolls_back_line_and_retry_succeeds(self):
        j = self.create()
        j.apply_world_event(tick(0, 0, 0))
        before_bytes = j.journal_path.read_bytes()
        before_state = j.snapshot()
        real_fsync = os.fsync
        calls = [0]

        def flaky_fsync(fd):
            calls[0] += 1
            if calls[0] == 1:
                raise OSError(errno.EIO, "I/O error")
            return real_fsync(fd)

        with mock.patch("alpha_life.journal.os.fsync", side_effect=flaky_fsync):
            with self.assertRaises(JournalError):
                j.apply_world_event(tick(1, 0, 100))
        self.assertEqual(calls[0], 2)  # failed append fsync + rollback fsync
        self.assertFalse(j.locked)
        self.assertEqual(j.snapshot(), before_state)
        self.assertEqual(j.journal_path.read_bytes(), before_bytes)
        self.assertEqual(j.apply_world_event(tick(1, 0, 100)), "applied")
        j.close()
        j = self.load()
        self.assertEqual((j.last_seq, j.elapsed_ms, j.record_count), (1, 100, 2))

    def test_snapshot_write_failure_keeps_committed_record_and_reload_recovers(self):
        j = self.create()
        j.apply_world_event(tick(0, 0, 0))
        with mock.patch("alpha_life.journal.os.replace",
                        side_effect=OSError(errno.EIO, "replace failed")):
            with self.assertRaises(JournalError) as ctx:
                j.apply_world_event(tick(1, 0, 200))
        self.assertIn("snapshot", str(ctx.exception).lower())
        # Commit point already passed: state stays applied and unlocked.
        self.assertFalse(j.locked)
        self.assertEqual((j.last_seq, j.elapsed_ms, j.record_count), (1, 200, 2))
        lines = j.journal_path.read_text(encoding="utf-8").splitlines()
        self.assertEqual(len(lines), 2)
        self.assertEqual((json.loads(lines[1])["seq"], json.loads(lines[1])["type"]), (1, "tick"))
        # Re-applying the same record is a duplicate, not lost and not a conflict.
        self.assertEqual(j.apply_world_event(tick(1, 0, 200)), "duplicate")
        j.close()
        j = self.load()
        self.assertFalse(j.locked)
        self.assertEqual((j.last_seq, j.elapsed_ms, j.sim_ms), (1, 200, 200))
        snap = json.loads(j.snapshot_path.read_text(encoding="utf-8"))
        self.assertEqual((snap["records"], snap["elapsed_ms"]), (2, 200))
        self.assertEqual(j.apply_world_event(tick(2, 200, 350)), "applied")
        self.assertEqual(j.elapsed_ms, 350)

    def test_directory_fsync_failure_after_commit_raises_but_record_is_durable(self):
        j = self.create()
        with mock.patch("alpha_life.journal._fsync_dir",
                        side_effect=OSError(errno.EIO, "dir fsync failed")):
            with self.assertRaises(JournalError):
                j.apply_world_event(tick(0, 0, 0))
        self.assertFalse(j.locked)
        self.assertEqual((j.last_seq, j.elapsed_ms, j.record_count), (0, 0, 1))
        self.assertEqual(len(j.journal_path.read_text(encoding="utf-8").splitlines()), 1)
        j.close()
        j = self.load()
        self.assertFalse(j.locked)
        self.assertEqual((j.last_seq, j.elapsed_ms), (0, 0))
        self.assertEqual(j.apply_world_event(tick(1, 0, 100)), "applied")
        j.close()
        j = self.load()
        self.assertEqual((j.last_seq, j.elapsed_ms), (1, 100))

    def test_create_directory_fsync_failure_raises_journal_error(self):
        root = self.root("createdirfail")
        with mock.patch("alpha_life.journal._fsync_dir",
                        side_effect=OSError(errno.EIO, "dir fsync failed")):
            with self.assertRaises(JournalError):
                LifeJournal.create(root)
        # The failed create released its writer lock.
        other = LifeJournal.create(self.root("other"))
        self.track(other)

    def test_truncated_last_journal_line_is_discarded_without_lock(self):
        j = self.create("torn")
        j.apply_world_event(tick(0, 0, 0))
        j.apply_world_event(tick(1, 0, 100))
        j.close()
        with open(j.journal_path, "ab") as fh:
            fh.write(b'{"v":1,"type":"tick","session":"s7"')
        j = self.load("torn")
        self.assertFalse(j.locked)
        self.assertEqual((j.last_seq, j.elapsed_ms, j.sim_ms), (1, 100, 100))
        self.assertEqual(len(j.journal_path.read_text(encoding="utf-8").splitlines()), 2)
        self.assertEqual(j.apply_world_event(tick(2, 100, 250)), "applied")
        j.close()
        j = self.load("torn")
        self.assertEqual((j.last_seq, j.elapsed_ms), (2, 250))

    def test_corrupted_middle_journal_line_keeps_prefix_locks_and_persists(self):
        j = self.create("middle")
        j.apply_world_event(tick(0, 0, 0))
        j.apply_world_event(tick(1, 0, 100))
        j.apply_world_event(tick(2, 100, 200))
        j.close()
        lines = j.journal_path.read_text(encoding="utf-8").splitlines()
        self.assertEqual(len(lines), 3)
        lines[1] = '{"not":"a tick"}'
        j.journal_path.write_text("\n".join(lines) + "\n", encoding="utf-8")
        j = self.load("middle")
        self.assertTrue(j.locked)
        self.assertIn("journal line 2", j.lock_reason)
        self.assertEqual((j.last_seq, j.elapsed_ms, j.sim_ms), (0, 0, 0))
        snap = json.loads(j.snapshot_path.read_text(encoding="utf-8"))
        self.assertTrue(snap["locked"])
        self.assertIn("journal line 2", snap["locked_reason"])
        with self.assertRaises(JournalLockedError):
            j.apply_world_event(tick(1, 0, 100))
        j.close()
        j = self.load("middle")
        self.assertTrue(j.locked)
        self.assertIn("journal line 2", j.lock_reason)
        self.assertEqual(j.last_seq, 0)

    def test_journal_deleted_or_replaced_underneath_locks_and_never_recreates(self):
        j = self.create("unlinked")
        j.apply_world_event(tick(0, 0, 0))
        j.journal_path.unlink()
        with self.assertRaises(JournalError) as ctx:
            j.apply_world_event(tick(1, 0, 100))
        self.assertIn("journal", str(ctx.exception).lower())
        self.assertTrue(j.locked)
        self.assertFalse(j.journal_path.exists())  # never silently recreated
        self.assertEqual((j.last_seq, j.elapsed_ms), (0, 0))
        with self.assertRaises(JournalLockedError):
            j.apply_world_event(tick(1, 0, 100))

        replaced = self.create("replaced")
        replaced.apply_world_event(tick(0, 0, 0))
        new_file = replaced.journal_path.with_name("journal.new")
        new_file.write_bytes(b"")
        os.replace(new_file, replaced.journal_path)  # new inode at the same path
        with self.assertRaises(JournalError):
            replaced.apply_world_event(tick(1, 0, 100))
        self.assertTrue(replaced.locked)
        self.assertEqual(replaced.journal_path.read_bytes(), b"")  # not written by us
        self.assertEqual(replaced.last_seq, 0)

        truncated = self.create("truncated_live")
        truncated.apply_world_event(tick(0, 0, 0))
        truncated.journal_path.write_bytes(b"")  # same inode, truncated underneath
        with self.assertRaises(JournalError):
            truncated.apply_world_event(tick(1, 0, 100))
        self.assertTrue(truncated.locked)
        self.assertEqual(truncated.journal_path.read_bytes(), b"")
        self.assertEqual(truncated.last_seq, 0)


CHILD_CRASH_WRITER = (
    "import json, sys\n"
    "sys.path.insert(0, sys.argv[2])\n"
    "from alpha_life.contract import parse_message\n"
    "from alpha_life.journal import LifeJournal\n"
    "journal = LifeJournal.load(sys.argv[1])\n"
    "def tick(seq, a, b):\n"
    "    return parse_message(json.dumps({'v':1,'type':'tick','session':'s7','world':'w2',\n"
    "        'revision':'r3','line':'b1','generation':4,'seq':seq,'sim_ms':b,'from_ms':a}))\n"
    "journal.apply_world_event(tick(0, 0, 0))\n"
    "journal.apply_world_event(tick(1, 0, 120))\n"
    "print('written', flush=True)\n"
    "sys.stdin.readline()\n"
)

CHILD_EXIT_WRITER = (
    CHILD_CRASH_WRITER.replace("import json, sys\n", "import json, os, sys\n")
    .replace("sys.stdin.readline()\n", "os._exit(1)\n")
)


class CrashConsistencyTests(_JournalCase):
    def _spawn_writer(self, script, name):
        root = self.root(name)
        proc = subprocess.Popen(
            [sys.executable, "-c", script, str(root), str(SERVICE_DIR)],
            stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
            text=True,
        )

        def reap():
            if proc.poll() is None:
                proc.kill()
            try:
                proc.wait(timeout=5)
            except Exception:
                pass
            for stream in (proc.stdin, proc.stdout, proc.stderr):
                try:
                    stream.close()
                except Exception:
                    pass

        self.addCleanup(reap)
        ready, _, _ = select.select([proc.stdout], [], [], 15)
        if not ready:
            reap()
            self.fail("child writer did not write in time")
        line = proc.stdout.readline().strip()
        if line != "written":
            reap()
            self.fail(f"child writer failed: {line!r}")
        return proc, root

    def test_sigkill_without_close_keeps_only_committed_records_and_locks_writer(self):
        seed = LifeJournal.create(self.root("crash"))
        seed.close()
        proc, root = self._spawn_writer(CHILD_CRASH_WRITER, "crash")
        # While the child still holds the flock, a second writer is rejected.
        with self.assertRaises(WriterLockError):
            LifeJournal.load(root)
        proc.kill()  # SIGKILL, no close()
        proc.wait(timeout=10)
        j = self.track(LifeJournal.load(root))
        self.assertFalse(j.locked)
        self.assertEqual((j.last_seq, j.elapsed_ms, j.sim_ms, j.record_count), (1, 120, 120, 2))
        self.assertEqual([m.seq for m in j.reconcile(0)], [1])
        self.assertEqual(j.apply_world_event(tick(2, 120, 200)), "applied")
        j.close()
        j = self.load("crash")
        self.assertEqual((j.last_seq, j.elapsed_ms), (2, 200))

    def test_os_exit_without_close_keeps_committed_records_and_not_locked(self):
        seed = LifeJournal.create(self.root("exitcrash"))
        seed.close()
        proc, root = self._spawn_writer(CHILD_EXIT_WRITER, "exitcrash")
        proc.wait(timeout=10)
        self.assertEqual(proc.returncode, 1)
        j = self.track(LifeJournal.load(root))
        self.assertFalse(j.locked)
        self.assertEqual((j.last_seq, j.elapsed_ms, j.record_count), (1, 120, 2))
        self.assertEqual(j.apply_world_event(tick(2, 120, 200)), "applied")
        self.assertEqual((j.last_seq, j.elapsed_ms), (2, 200))


if __name__ == "__main__":
    unittest.main()
