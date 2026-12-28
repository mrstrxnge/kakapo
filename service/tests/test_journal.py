"""Tests for the durable life journal (alpha_life/journal.py)."""

from __future__ import annotations

import json
import tempfile
import time
import unittest
from pathlib import Path

from alpha_life.contract import parse_message
from alpha_life.journal import (
    JournalError,
    JournalLockedError,
    LifeJournal,
    WriterLockError,
)

SNAPSHOT_KEYS = {
    "schema", "profile_key", "locked", "locked_reason", "binding",
    "records", "pending_acks", "sim_ms", "elapsed_ms",
}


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
        j.apply_world_event(tick(0, 0, 100))
        j.close()
        with self.assertRaises(JournalError):
            LifeJournal.create(Path(self._tmp.name) / "profile")
        j = self.load()
        self.assertEqual((j.last_seq, j.elapsed_ms, j.sim_ms), (0, 100, 100))

    # --- (b) gap-free order, dedupe, locking ---

    def test_time_accounting_adds_confirmed_intervals_exactly_once(self):
        j = self.create()
        self.assertEqual(j.apply_world_event(tick(0, 0, 18200)), "applied")
        self.assertEqual(j.elapsed_ms, 18200)
        before = j.elapsed_ms
        # Handoff example interval: 18200 -> 18400 adds exactly 200 ms.
        self.assertEqual(j.apply_world_event(tick(1, 18200, 18400)), "applied")
        self.assertEqual(j.elapsed_ms - before, 200)
        self.assertEqual((j.sim_ms, j.last_seq, j.record_count), (18400, 1, 2))
        # A second confirmed event at the same sim_ms adds nothing.
        self.assertEqual(j.apply_world_event(tick(2, 18400, 18400)), "applied")
        self.assertEqual((j.elapsed_ms, j.sim_ms), (18400, 18400))

    def test_offline_time_and_wall_clock_add_nothing(self):
        j = self.create()
        time.sleep(0.05)
        self.assertEqual((j.elapsed_ms, j.sim_ms, j.last_seq), (0, 0, -1))
        j.close()
        time.sleep(0.05)
        j = self.load()
        self.assertEqual((j.elapsed_ms, j.sim_ms, j.last_seq), (0, 0, -1))
        j.apply_world_event(tick(0, 0, 100))
        j.close()
        time.sleep(0.05)
        j = self.load()
        self.assertEqual((j.elapsed_ms, j.sim_ms, j.record_count), (100, 100, 1))

    def test_duplicate_is_a_noop_and_conflict_locks(self):
        j = self.create()
        j.apply_world_event(tick(0, 0, 100))
        state = j.snapshot()
        self.assertEqual(j.apply_world_event(tick(0, 0, 100)), "duplicate")
        self.assertEqual(j.snapshot(), state)  # no state change at all
        self.assertEqual(j.pending_acks, (0,))

        with self.assertRaises(JournalError):
            j.apply_world_event(tick(0, 0, 150))
        self.assertTrue(j.locked)
        self.assertEqual((j.last_seq, j.elapsed_ms, j.sim_ms), (0, 100, 100))
        with self.assertRaises(JournalLockedError):
            j.apply_world_event(tick(1, 100, 200))
        with self.assertRaises(JournalLockedError):
            j.reconcile(0)
        j.close()
        j = self.load()
        self.assertTrue(j.locked)
        self.assertEqual((j.last_seq, j.elapsed_ms, j.sim_ms), (0, 100, 100))
        with self.assertRaises(JournalError):
            j.apply_world_event(tick(1, 100, 200))

    def test_gap_locks(self):
        j = self.create()
        with self.assertRaises(JournalError) as ctx:
            j.apply_world_event(tick(1, 0, 100))
        self.assertIn("gap", str(ctx.exception))
        self.assertTrue(j.locked)
        self.assertEqual((j.last_seq, j.elapsed_ms), (-1, 0))

    def test_time_break_locks_and_keeps_state(self):
        j = self.create()
        j.apply_world_event(tick(0, 0, 100))
        with self.assertRaises(JournalError) as ctx:
            j.apply_world_event(tick(1, 120, 150))  # must start at from_ms == 100
        self.assertIn("time break", str(ctx.exception))
        self.assertTrue(j.locked)
        self.assertEqual((j.last_seq, j.elapsed_ms, j.sim_ms), (0, 100, 100))

    def test_foreign_binding_locks_and_keeps_binding(self):
        j = self.create()
        j.apply_world_event(tick(0, 0, 100))
        with self.assertRaises(JournalError) as ctx:
            j.apply_world_event(tick(1, 100, 200, world="w9"))
        self.assertIn("binding", str(ctx.exception).lower())
        self.assertTrue(j.locked)
        self.assertEqual(j.binding, {"world": "w2", "revision": "r3", "line": "b1"})
        self.assertEqual(j.last_seq, 0)
        # a different line or revision is foreign as well
        for field in ("revision", "line"):
            other = self.create("foreign_" + field)
            other.apply_world_event(tick(0, 0, 100))
            with self.assertRaises(JournalError):
                other.apply_world_event(tick(1, 100, 200, **{field: "x1"}))
            self.assertTrue(other.locked)

    def test_duplicate_compares_full_record_content(self):
        j = self.create()
        j.apply_world_event(tick(0, 0, 50))
        j.apply_world_event(result(1, 50, 250))
        self.assertEqual(j.apply_world_event(result(1, 50, 250)), "duplicate")
        with self.assertRaises(JournalError):
            j.apply_world_event(result(1, 50, 250, status="aborted"))
        self.assertTrue(j.locked)

    def test_invalid_input_does_not_lock_the_journal(self):
        j = self.create()
        with self.assertRaises(JournalError):
            j.apply_world_event('{"v":1,"type":"tick"')
        with self.assertRaises(JournalError):
            j.apply_world_event(ack(0))
        self.assertFalse(j.locked)
        self.assertEqual(j.apply_world_event(tick(0, 0, 50)), "applied")

    # --- (d) acknowledgement ---

    def test_ack_for_and_ack_only_closes_delivery(self):
        j = self.create()
        j.apply_world_event(tick(0, 0, 100))
        j.apply_world_event(result(1, 100, 300))
        self.assertEqual(j.ack_for(0), {"world": "w2", "revision": "r3", "line": "b1", "seq": 0, "op": None})
        self.assertEqual(j.ack_for(1), {"world": "w2", "revision": "r3", "line": "b1", "seq": 1, "op": "o32"})
        self.assertEqual(j.pending_acks, (0, 1))
        before = j.snapshot()
        # ack after reconnect: new session and generation, same binding
        self.assertEqual(j.apply_ack(ack(1, "o32", session="s8", generation=1)), "closed")
        after = j.snapshot()
        self.assertEqual(after["pending_acks"], [0])
        for key in ("records", "sim_ms", "elapsed_ms", "binding", "locked", "profile_key", "schema"):
            self.assertEqual(after[key], before[key], key)
        self.assertEqual(j.apply_ack(ack(1, "o32")), "already_closed")
        self.assertEqual(j.snapshot(), after)
        with self.assertRaises(JournalError):
            j.apply_ack(ack(1, "o99"))
        with self.assertRaises(JournalError):
            j.apply_ack(ack(1, "o32", world="w9"))
        with self.assertRaises(JournalError):
            j.apply_ack(ack(7, "o32"))
        self.assertEqual(j.snapshot(), after)  # rejected acks changed nothing
        j.close()
        j = self.load()
        self.assertEqual(j.pending_acks, (0,))
        self.assertEqual(j.elapsed_ms, 300)

    # --- (e) reconcile ---

    def test_reconcile_returns_missing_and_repeats_open_last_delivery(self):
        j = self.create()
        j.apply_world_event(tick(0, 0, 100))
        j.apply_world_event(tick(1, 100, 150))
        j.apply_world_event(result(2, 150, 300))
        self.assertEqual([m.seq for m in j.reconcile(0)], [1, 2])
        self.assertEqual([m.seq for m in j.reconcile(1)], [2])
        self.assertEqual([m.seq for m in j.reconcile(2)], [2])  # open delivery repeats
        self.assertEqual(j.apply_ack(ack(2, "o32")), "closed")
        self.assertEqual(j.reconcile(2), [])
        self.assertEqual([m.seq for m in j.reconcile(1)], [2])
        self.assertEqual([m.seq for m in j.reconcile(0)], [1, 2])
        rec = j.reconcile(1)[0]
        self.assertEqual((rec.type, rec.seq, rec.status, rec.op), ("result", 2, "applied", "o32"))

    def test_reconcile_ahead_of_journal_errors_and_locks(self):
        j = self.create()
        with self.assertRaises(JournalError) as ctx:
            j.reconcile(0)  # nothing processed yet
        self.assertIn("ahead", str(ctx.exception))
        self.assertTrue(j.locked)
        self.assertEqual(j.last_seq, -1)

        fresh = self.create("ahead")
        fresh.apply_world_event(tick(0, 0, 100))
        fresh.apply_world_event(tick(1, 100, 200))
        with self.assertRaises(JournalError):
            fresh.reconcile(3)
        self.assertTrue(fresh.locked)
        with self.assertRaises(JournalLockedError):
            fresh.apply_world_event(tick(2, 200, 300))

    # --- (f) persistence and corruption recovery ---

    def test_corrupt_snapshot_restores_last_intact_version_and_locks(self):
        j = self.create()
        j.apply_world_event(tick(0, 0, 100))
        j.apply_world_event(tick(1, 100, 250))
        key = j.profile_key
        j.close()
        self.assertTrue(j.backup_path.exists())
        j.snapshot_path.write_text("{ not json", encoding="utf-8")
        j = self.load()
        self.assertTrue(j.locked)
        self.assertEqual(j.profile_key, key)
        self.assertEqual((j.last_seq, j.sim_ms, j.elapsed_ms), (1, 250, 250))
        self.assertEqual(j.pending_acks, (0, 1))
        self.assertIn("profile.json", j.lock_reason)
        with self.assertRaises(JournalLockedError):
            j.apply_world_event(tick(2, 250, 300))
        j.close()
        j = self.load()
        self.assertTrue(j.locked)
        self.assertEqual((j.last_seq, j.elapsed_ms), (1, 250))

    def test_snapshot_behind_journal_catches_up_without_locking(self):
        j = self.create()
        j.apply_world_event(tick(0, 0, 100))
        j.apply_world_event(tick(1, 100, 250))
        old_backup = j.backup_path.read_bytes()  # snapshot of the state after 1 record
        j.close()
        j.snapshot_path.write_bytes(old_backup)  # crash after journal append, before snapshot replace
        j = self.load()
        self.assertFalse(j.locked)
        self.assertEqual((j.last_seq, j.sim_ms, j.elapsed_ms), (1, 250, 250))
        self.assertEqual(j.pending_acks, (0, 1))
        self.assertEqual(j.apply_world_event(tick(2, 250, 300)), "applied")

    def test_unreadable_profile_or_journal_is_never_reset_to_empty(self):
        j = self.create("noprofile")
        j.close()
        j.snapshot_path.write_text("garbage", encoding="utf-8")
        j.backup_path.write_text("garbage", encoding="utf-8")
        with self.assertRaises(JournalError):
            LifeJournal.load(Path(self._tmp.name) / "noprofile")

        j = self.create("nojournal")
        j.apply_world_event(tick(0, 0, 100))
        j.close()
        j.journal_path.unlink()
        with self.assertRaises(JournalError):
            LifeJournal.load(Path(self._tmp.name) / "nojournal")

    def test_torn_journal_tail_is_discarded_and_writes_continue(self):
        j = self.create()
        j.apply_world_event(tick(0, 0, 100))
        j.close()
        with open(j.journal_path, "ab") as fh:
            fh.write(b'{"v":1,"type":"tick","session":"s7"')
        j = self.load()
        self.assertFalse(j.locked)
        self.assertEqual((j.last_seq, j.elapsed_ms, j.sim_ms), (0, 100, 100))
        self.assertEqual(j.apply_world_event(tick(1, 100, 200)), "applied")
        j.close()
        j = self.load()
        self.assertEqual((j.last_seq, j.elapsed_ms), (1, 200))
        lines = j.journal_path.read_text(encoding="utf-8").splitlines()
        self.assertEqual(len(lines), 2)

    def test_corrupt_journal_line_keeps_intact_prefix_and_locks(self):
        j = self.create()
        j.apply_world_event(tick(0, 0, 100))
        j.apply_world_event(tick(1, 100, 200))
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
        j.apply_world_event(tick(0, 0, 100))
        j.apply_world_event(tick(1, 100, 250))
        snap = json.loads(j.snapshot_path.read_text(encoding="utf-8"))
        bak = json.loads(j.backup_path.read_text(encoding="utf-8"))
        self.assertEqual((snap["records"], snap["elapsed_ms"]), (2, 250))
        self.assertEqual((bak["records"], bak["elapsed_ms"]), (1, 100))
        self.assertEqual(bak["profile_key"], j.profile_key)

    # --- (g) single writer ---

    def test_single_writer_lock(self):
        j = self.create()
        with self.assertRaises(WriterLockError) as ctx:
            LifeJournal.load(Path(self._tmp.name) / "profile")
        self.assertIn("lock", str(ctx.exception).lower())
        with self.assertRaises(WriterLockError):
            LifeJournal.create(Path(self._tmp.name) / "profile")
        self.assertEqual(j.apply_world_event(tick(0, 0, 100)), "applied")  # first writer still works
        j.close()
        j2 = self.load()
        self.assertEqual(j2.last_seq, 0)
        j2.close()
        j3 = self.load()
        self.assertEqual(j3.last_seq, 0)


if __name__ == "__main__":
    unittest.main()
