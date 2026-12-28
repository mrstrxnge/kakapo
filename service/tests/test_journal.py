"""Tests for the durable life journal (alpha_life/journal.py)."""

from __future__ import annotations

import json
import select
import subprocess
import sys
import tempfile
import threading
import time
import unittest
from pathlib import Path

from alpha_life.contract import ErrorCode, parse_message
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
           line="b1", session="s7", generation=4):
    return parse_message(json.dumps({
        "v": 1, "type": "result", "session": session, "world": world, "revision": revision,
        "line": line, "generation": generation, "frame": "f19", "op": op, "seq": seq,
        "status": status, "sim_ms": sim_ms, "sensed": {"contact": True, "load": "present"},
        "pose_seq": 81, "base_seq": seq - 1, "from_ms": from_ms,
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
        j.apply_world_event(result(2, 50, 250))
        self.assertEqual(j.apply_world_event(result(2, 50, 250)), "duplicate")
        with self.assertRaises(JournalError):
            j.apply_world_event(result(2, 50, 250, status="aborted"))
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
        res = result(2, 100, 250, op="o32")
        j.apply_world_event(res)
        res.sensed.contact = False
        res.op = "o99"
        res.seq = 7
        got = j.record_at(2)
        self.assertEqual((got.seq, got.op, got.sensed.contact), (2, "o32", True))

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
        self.assertEqual(j.apply_world_event(progress(1, 0, 50, op="o1")), "applied")
        self.assertEqual(j.apply_world_event(progress(2, 50, 100, op="o1")), "applied")
        self.assertEqual(j.apply_world_event(result(3, 100, 200, op="o1")), "applied")
        with self.assertRaises(JournalError) as ctx:
            j.apply_world_event(progress(4, 200, 250, op="o1"))
        self.assertEqual(ctx.exception.code, ErrorCode.ProtocolConflict)
        self.assertTrue(j.locked)
        self.assertEqual((j.last_seq, j.elapsed_ms, j.sim_ms), (3, 200, 200))
        with self.assertRaises(JournalLockedError):
            j.apply_world_event(result(4, 200, 300, op="o2"))

        second = self.create("second_result")
        second.apply_world_event(tick(0, 0, 0))
        second.apply_world_event(result(1, 0, 100, op="o1"))
        with self.assertRaises(JournalError) as ctx:
            second.apply_world_event(result(2, 100, 200, op="o1"))
        self.assertEqual(ctx.exception.code, ErrorCode.ProtocolConflict)
        self.assertTrue(second.locked)
        self.assertEqual((second.last_seq, second.elapsed_ms), (1, 100))

        # a result without prior progress is fine, and ops are independent
        plain = self.create("plain_result")
        plain.apply_world_event(tick(0, 0, 0))
        plain.apply_world_event(result(1, 0, 100, op="o1"))
        plain.apply_world_event(result(2, 100, 200, op="o2"))
        self.assertEqual((plain.last_seq, plain.elapsed_ms), (2, 200))

        # replaying the identical result is a duplicate no-op, not a second result
        duplicate = self.create("duplicate_result")
        duplicate.apply_world_event(tick(0, 0, 0))
        rec = result(1, 0, 100, op="o1")
        duplicate.apply_world_event(rec)
        self.assertEqual(duplicate.apply_world_event(rec), "duplicate")
        self.assertFalse(duplicate.locked)

    # --- (d) acknowledgement ---

    def test_ack_for_and_ack_only_closes_delivery(self):
        j = self.create()
        j.apply_world_event(tick(0, 0, 0))
        j.apply_world_event(progress(1, 0, 100, op="o32"))
        j.apply_world_event(result(2, 100, 300, op="o32"))
        self.assertEqual(j.ack_for(2), {"world": "w2", "revision": "r3", "line": "b1", "seq": 2, "op": "o32"})
        for seq in (0, 1):
            with self.assertRaises(JournalError) as ctx:
                j.ack_for(seq)  # tick/progress have no delivery to acknowledge
            self.assertEqual(ctx.exception.code, ErrorCode.BadValue)
        self.assertEqual(j.pending_acks, (2,))
        before = j.snapshot()
        # ack after reconnect: new session and generation, same binding
        self.assertEqual(j.apply_ack(ack(2, "o32", session="s8", generation=1)), "closed")
        after = j.snapshot()
        self.assertEqual(after["pending_acks"], [])
        for key in ("records", "sim_ms", "elapsed_ms", "binding", "locked", "profile_key", "schema"):
            self.assertEqual(after[key], before[key], key)
        self.assertEqual(j.apply_ack(ack(2, "o32")), "already_closed")
        self.assertEqual(j.snapshot(), after)
        with self.assertRaises(JournalError):
            j.apply_ack(ack(2, "o99"))
        with self.assertRaises(JournalError):
            j.apply_ack(ack(2, "o32", world="w9"))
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
        j.apply_world_event(progress(1, 0, 50, op="o1"))
        self.assertEqual(j.pending_acks, ())
        j.apply_world_event(result(2, 50, 150, op="o1"))
        self.assertEqual(j.pending_acks, (2,))
        j.apply_world_event(tick(3, 150, 200))
        self.assertEqual(j.pending_acks, (2,))
        self.assertEqual(j.snapshot()["pending_acks"], [2])
        j.close()
        j = self.load()
        self.assertEqual(j.pending_acks, (2,))
        self.assertEqual(j.apply_ack(ack(2, "o1")), "closed")
        self.assertEqual(j.pending_acks, ())

    def test_ack_for_and_apply_ack_reject_non_result_records(self):
        j = self.create()
        j.apply_world_event(tick(0, 0, 0))
        j.apply_world_event(progress(1, 0, 50, op="o1"))
        j.apply_world_event(result(2, 50, 150, op="o1"))
        for seq in (0, 1, -1, 3, "1"):
            with self.assertRaises(JournalError) as ctx:
                j.ack_for(seq)
            self.assertEqual(ctx.exception.code, ErrorCode.BadValue, seq)
        self.assertEqual(j.ack_for(2)["op"], "o1")
        for seq in (0, 1):
            with self.assertRaises(JournalError) as ctx:
                j.apply_ack(ack(seq, "o1"))
            self.assertEqual(ctx.exception.code, ErrorCode.BadValue, seq)
        self.assertEqual(j.pending_acks, (2,))
        self.assertFalse(j.locked)
        self.assertEqual(j.apply_ack(ack(2, "o1")), "closed")

    # --- (e) reconcile ---

    def test_reconcile_returns_missing_and_repeats_open_result_delivery(self):
        j = self.create()
        j.apply_world_event(tick(0, 0, 0))
        j.apply_world_event(tick(1, 0, 100))
        j.apply_world_event(tick(2, 100, 150))
        j.apply_world_event(result(3, 150, 300))
        self.assertEqual([m.seq for m in j.reconcile(0)], [1, 2, 3])
        self.assertEqual([m.seq for m in j.reconcile(1)], [2, 3])
        self.assertEqual([m.seq for m in j.reconcile(2)], [3])
        self.assertEqual([m.seq for m in j.reconcile(3)], [3])  # open delivery repeats
        self.assertEqual(j.apply_ack(ack(3, "o32")), "closed")
        self.assertEqual(j.reconcile(3), [])
        self.assertEqual([m.seq for m in j.reconcile(2)], [3])
        self.assertEqual([m.seq for m in j.reconcile(1)], [2, 3])
        self.assertEqual([m.seq for m in j.reconcile(0)], [1, 2, 3])
        rec = j.reconcile(2)[0]
        self.assertEqual((rec.type, rec.seq, rec.status, rec.op), ("result", 3, "applied", "o32"))

    def test_lost_ack_reconcile_replays_unacked_result_after_later_ticks(self):
        j = self.create()
        j.apply_world_event(tick(0, 0, 0))
        j.apply_world_event(result(1, 0, 100, op="o1"))
        j.apply_world_event(tick(2, 100, 200))
        self.assertEqual(j.pending_acks, (1,))
        self.assertEqual([m.seq for m in j.reconcile(2)], [1])
        self.assertEqual([m.seq for m in j.reconcile(1)], [2, 1])
        self.assertEqual([m.seq for m in j.reconcile(0)], [1, 2])
        self.assertEqual([m.seq for m in j.reconcile(2)], [1])  # stable replay
        replay = j.reconcile(2)[0]
        self.assertEqual(
            (replay.type, replay.seq, replay.status, replay.op),
            ("result", 1, "applied", "o1"),
        )
        self.assertEqual(j.apply_ack(ack(1, "o1")), "closed")
        self.assertEqual([m.seq for m in j.reconcile(2)], [])
        self.assertEqual([m.seq for m in j.reconcile(1)], [2])
        self.assertEqual([m.seq for m in j.reconcile(0)], [1, 2])
        # ticking on does not create any new pending ack
        j.apply_world_event(tick(3, 200, 250))
        self.assertEqual(j.pending_acks, ())
        self.assertEqual([m.seq for m in j.reconcile(3)], [])

        # every unacked result at or before after_seq is replayed, in seq order
        multiple = self.create("multi")
        multiple.apply_world_event(tick(0, 0, 0))
        multiple.apply_world_event(result(1, 0, 100, op="o1"))
        multiple.apply_world_event(result(2, 100, 150, op="o2"))
        multiple.apply_world_event(tick(3, 150, 200))
        self.assertEqual(multiple.pending_acks, (1, 2))
        self.assertEqual([m.seq for m in multiple.reconcile(3)], [1, 2])
        self.assertEqual([m.seq for m in multiple.reconcile(2)], [3, 1, 2])
        self.assertEqual([m.seq for m in multiple.reconcile(0)], [1, 2, 3])
        self.assertEqual(multiple.apply_ack(ack(1, "o1")), "closed")
        self.assertEqual([m.seq for m in multiple.reconcile(3)], [2])
        self.assertEqual([m.seq for m in multiple.reconcile(0)], [1, 2, 3])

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
        j.apply_world_event(result(1, 0, 100, op="o1"))
        stale = j.backup_path.read_bytes()  # snapshot of the state after seq 0
        j.apply_world_event(tick(2, 100, 200))
        j.close()
        j.snapshot_path.write_bytes(stale)  # crash after journal append, before snapshot replace
        j = self.load()
        self.assertFalse(j.locked)
        self.assertEqual((j.last_seq, j.sim_ms, j.elapsed_ms), (2, 200, 200))
        self.assertEqual(j.pending_acks, (1,))
        self.assertEqual(j.apply_ack(ack(1, "o1")), "closed")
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
        j.apply_world_event(result(1, 0, 100))
        j.close()
        j.close()  # idempotent
        state = j.snapshot()
        journal_bytes = j.journal_path.read_bytes()
        snap_bytes = j.snapshot_path.read_bytes()
        with self.assertRaises(JournalLockedError) as ctx:
            j.apply_world_event(tick(2, 100, 200))
        self.assertIn("closed", str(ctx.exception).lower())
        with self.assertRaises(JournalLockedError) as ctx:
            j.apply_ack(ack(1, "o32"))
        self.assertIn("closed", str(ctx.exception).lower())
        with self.assertRaises(JournalLockedError):
            j.reconcile(1)  # must not persist a lock after close
        self.assertEqual(j.snapshot(), state)
        self.assertEqual((j.last_seq, j.elapsed_ms, j.pending_acks), (1, 100, (1,)))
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


if __name__ == "__main__":
    unittest.main()
