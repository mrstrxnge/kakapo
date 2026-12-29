import json
import os
import sys
import tempfile
import unittest
from pathlib import Path

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from alpha_life.deterministic import DeterministicService, parse_script  # noqa: E402
from alpha_life.journal import JournalError  # noqa: E402


def _tick(seq, sim, frm):
    return {"v": 1, "type": "tick", "session": "s1", "world": "alpha01", "revision": "r1", "line": "b1",
            "generation": 1, "seq": seq, "sim_ms": sim, "from_ms": frm}


def _replay(record):
    return {"v": 1, "type": "replay", "session": record["session"], "world": record["world"],
            "revision": record["revision"], "line": record["line"], "generation": record["generation"],
            "record": record}


class DeterministicServiceTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        root = Path(self.tmp.name)
        self.service = DeterministicService(root / "profile", "alpha01", "r1", "b1",
                                            parse_script("gehen:0.4,drehen:90"))
        self.base = root

    def tearDown(self):
        try:
            self.service.journal.close()
        except Exception:
            pass
        self.tmp.cleanup()

    def _accept_via(self, observe, action=None):
        action = action or {"kind": "gehen", "distance_m": 0.4}
        return {"v": 1, "type": "accept", "session": observe["session"], "world": "alpha01", "revision": "r1",
                "line": "b1", "generation": observe["generation"], "seq": observe["seq"] + 1,
                "sim_ms": 0, "from_ms": 0, "op": observe["op"], "base_seq": observe["seq"],
                "frame": observe["frame"], "pose_seq": observe["pose_seq"], "action": action}

    def test_full_cycle_offer_observe_propose_result_ack(self):
        svc = self.service
        offer = svc.make_offer()
        self.assertEqual(offer["processed_seq"], -1)
        self.assertEqual(offer["open_op"], None)
        self.assertEqual(offer["profile_key"], svc.journal.profile_key)

        # start tick replay
        self.assertEqual(svc.on_world_message(_replay(_tick(0, 0, 0)), None, None), [])
        self.assertEqual(svc.journal.last_seq, 0)

        reconcile = svc.on_ready("s1", 1)
        self.assertEqual(reconcile[0]["type"], "reconcile")
        self.assertEqual(reconcile[0]["after_seq"], 0)

        observe = {"v": 1, "type": "observe", "session": "s1", "world": "alpha01", "revision": "r1", "line": "b1",
                   "generation": 1, "seq": 0, "frame": "f1", "pose_seq": 1, "op": "o1", "sim_ms": 0,
                   "remaining_ms": 8000, "image": {"format": "png", "width": 448, "height": 336}}
        out = svc.on_world_message(observe, "s1", 1)
        self.assertEqual(len(out), 1)
        prop = out[0]
        self.assertEqual(prop["type"], "propose")
        self.assertEqual(prop["op"], "o1")
        self.assertEqual(prop["base_seq"], 0)
        self.assertEqual(prop["frame"], "f1")
        self.assertEqual(prop["action"], {"kind": "gehen", "distance_m": 0.4})

        accept = self._accept_via(observe)
        self.assertEqual(svc.on_world_message(_replay(accept), "s1", 1), [])
        result = {"v": 1, "type": "result", "session": "s1", "world": "alpha01", "revision": "r1", "line": "b1",
                  "generation": 1, "frame": "f1", "op": "o1", "seq": 2, "status": "applied", "sim_ms": 200,
                  "sensed": {"contact": False, "load": "none"}, "pose_seq": 9, "base_seq": 0, "from_ms": 0,
                  "pose": {"x": 0, "y": 0, "z": -1.4, "body_yaw_deg": 0, "head_yaw_deg": 0, "head_pitch_deg": 0}}
        acks = svc.on_world_message(_replay(result), "s1", 1)
        self.assertEqual(len(acks), 1)
        self.assertEqual(acks[0]["type"], "ack")
        self.assertEqual(acks[0]["op"], "o1")
        self.assertEqual(acks[0]["seq"], 2)
        self.assertEqual(svc.journal.last_seq, 2)
        self.assertEqual(svc.journal.sim_ms, 200)
        # opened reservation shows up as open op until the result is applied
        self.assertIn("o1", svc.journal.ops)

    def test_duplicate_result_is_acked_again_without_time_or_double_effect(self):
        svc = self.service
        svc.on_world_message(_replay(_tick(0, 0, 0)), None, None)
        observe = {"v": 1, "type": "observe", "session": "s1", "world": "alpha01", "revision": "r1", "line": "b1",
                   "generation": 1, "seq": 0, "frame": "f1", "pose_seq": 1, "op": "o1", "sim_ms": 0,
                   "remaining_ms": 8000, "image": {"format": "png", "width": 448, "height": 336}}
        accept = self._accept_via(observe)
        svc.on_world_message(_replay(accept), "s1", 1)
        result = {"v": 1, "type": "result", "session": "s1", "world": "alpha01", "revision": "r1", "line": "b1",
                  "generation": 1, "frame": "f1", "op": "o1", "seq": 2, "status": "applied", "sim_ms": 200,
                  "sensed": {"contact": False, "load": "none"}, "pose_seq": 9, "base_seq": 0, "from_ms": 0}
        self.assertEqual(len(svc.on_world_message(_replay(result), "s1", 1)), 1)
        acks = svc.on_world_message(_replay(result), "s1", 1)
        self.assertEqual(len(acks), 1, "a replayed result must be acknowledged again (lost ACK)")
        self.assertEqual(svc.journal.last_seq, 2)
        self.assertEqual(svc.journal.sim_ms, 200)

    def test_drop_ack_leaves_result_unacknowledged_then_replay_acks(self):
        root = Path(self.tmp.name)
        svc = DeterministicService(root / "profile2", "alpha01", "r1", "b1", parse_script("gehen:0.4"), drop_acks=1)
        try:
            svc.on_world_message(_replay(_tick(0, 0, 0)), None, None)
            observe = {"v": 1, "type": "observe", "session": "s1", "world": "alpha01", "revision": "r1", "line": "b1",
                       "generation": 1, "seq": 0, "frame": "f1", "pose_seq": 1, "op": "o1", "sim_ms": 0,
                       "remaining_ms": 8000, "image": {"format": "png", "width": 448, "height": 336}}
            accept = self._accept_via(observe)
            svc.on_world_message(_replay(accept), "s1", 1)
            result = {"v": 1, "type": "result", "session": "s1", "world": "alpha01", "revision": "r1", "line": "b1",
                      "generation": 1, "frame": "f1", "op": "o1", "seq": 2, "status": "applied", "sim_ms": 200,
                      "sensed": {"contact": False, "load": "none"}, "pose_seq": 9, "base_seq": 0, "from_ms": 0}
            self.assertEqual(svc.on_world_message(_replay(result), "s1", 1), [], "first ack is dropped")
            self.assertIn(2, [m.seq for m in svc.journal.reconcile(svc.journal.last_seq - 1 if False else 1)],
                          "reconcile must repeat the unacknowledged result")
            acks = svc.on_world_message(_replay(result), "s1", 1)
            self.assertEqual(len(acks), 1)
        finally:
            svc.journal.close()

    def test_conflicting_replay_locks_and_raises(self):
        svc = self.service
        svc.on_world_message(_replay(_tick(0, 0, 0)), None, None)
        bad = _tick(5, 100, 0)  # seq gap -> conflict
        with self.assertRaises(JournalError):
            svc.on_world_message(_replay(bad), "s1", 1)
        self.assertTrue(svc.journal.locked)
        self.assertEqual(svc.errors, 1)

    def test_empty_script_stays_silent(self):
        root = Path(self.tmp.name)
        svc = DeterministicService(root / "profile3", "alpha01", "r1", "b1", parse_script(""))
        try:
            observe = {"v": 1, "type": "observe", "session": "s1", "world": "alpha01", "revision": "r1", "line": "b1",
                       "generation": 1, "seq": 0, "frame": "f1", "pose_seq": 1, "op": "o1", "sim_ms": 0,
                       "remaining_ms": 8000, "image": {"format": "png", "width": 448, "height": 336}}
            self.assertEqual(svc.on_world_message(observe, "s1", 1), [], "silence is a valid deterministic policy")
        finally:
            svc.journal.close()


if __name__ == "__main__":
    unittest.main()
