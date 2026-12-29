import json
import os
import sys
import tempfile
import unittest
from pathlib import Path

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from alpha_life import contract  # noqa: E402
from alpha_life.deterministic import DeterministicService, ProtocolError, parse_script  # noqa: E402
from alpha_life.journal import JournalError  # noqa: E402


def _obs(seq=0, op="o1", frame="f1", pose_seq=1):
    return {"v": 1, "type": "observe", "session": "s1", "world": "w2", "revision": "r3", "line": "b1",
            "generation": 1, "seq": seq, "frame": frame, "pose_seq": pose_seq, "op": op, "sim_ms": 0,
            "remaining_ms": 8000, "image": {"format": "png", "width": 448, "height": 336}}


def _rec(v, kind, seq, session="s1", generation=1, **kw):
    d = {"v": 1, "type": kind, "session": session, "world": "w2", "revision": "r3", "line": "b1",
         "generation": generation, "seq": seq}
    d.update(kw)
    return d


def _tick(seq, sim, frm, **kw):
    return _rec(1, "tick", seq, sim_ms=sim, from_ms=frm, **kw)


def _accept(seq, base_seq, op="o1", sim=0, **kw):
    return _rec(1, "accept", seq, sim_ms=sim, from_ms=sim, op=op, base_seq=base_seq, frame="f1",
                pose_seq=1, action={"kind": "gehen", "distance_m": 0.4}, **kw)


def _result(seq, op="o1", base_seq=0, frm=0, sim=200, **kw):
    return _rec(1, "result", seq, frame="f1", op=op, status="applied", sim_ms=sim,
                sensed={"contact": False, "load": "none"}, pose_seq=9, base_seq=base_seq, from_ms=frm, **kw)


def _replay(record, session=None, generation=None):
    return {"v": 1, "type": "replay", "session": record["session"] if session is None else session,
            "world": record["world"], "revision": record["revision"], "line": record["line"],
            "generation": record["generation"] if generation is None else generation, "record": record}


class DeterministicServiceTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.root = Path(self.tmp.name)

    def tearDown(self):
        self.tmp.cleanup()

    def _svc(self, name="profile", script="gehen:0.4,drehen:90", **kw):
        svc = DeterministicService(self.root / name, "w2", "r3", "b1", parse_script(script), **kw)
        self.addCleanup(svc.journal.close)
        return svc

    def test_full_cycle_offer_observe_propose_result_ack(self):
        svc = self._svc()
        offer = svc.make_offer()
        self.assertEqual(offer["processed_seq"], -1)
        self.assertIsNone(offer["open_op"])
        self.assertEqual(offer["profile_key"], svc.journal.profile_key)
        # nothing is accepted before the binding is set
        with self.assertRaises(ProtocolError):
            svc.on_world_message(_replay(_tick(0, 0, 0)))
        svc.set_ready("s1", 1)
        self.assertEqual(svc.on_world_message(_replay(_tick(0, 0, 0))), [])
        self.assertEqual(svc.journal.last_seq, 0)
        conf = svc.request_sync(0)
        self.assertEqual(conf[0]["ctl"], "confirmed")
        self.assertEqual(conf[0]["processed_seq"], 0)

        out = svc.on_world_message(_obs(seq=0))
        self.assertEqual(len(out), 1)
        prop = out[0]
        self.assertEqual((prop["type"], prop["op"], prop["base_seq"], prop["frame"], prop["session"], prop["generation"]),
                         ("propose", "o1", 0, "f1", "s1", 1))
        self.assertEqual(prop["action"], {"kind": "gehen", "distance_m": 0.4})

        self.assertEqual(svc.on_world_message(_replay(_accept(1, 0))), [])
        acks = svc.on_world_message(_replay(_result(2, base_seq=0, frm=0, sim=200)))
        self.assertEqual(len(acks), 1)
        self.assertEqual((acks[0]["type"], acks[0]["op"], acks[0]["seq"], acks[0]["session"], acks[0]["generation"]),
                         ("ack", "o1", 2, "s1", 1))
        self.assertEqual(svc.journal.last_seq, 2)
        self.assertEqual(svc.journal.sim_ms, 200)

    def test_replayed_result_after_reconnect_acks_with_ACTIVE_binding(self):
        svc = self._svc()
        svc.set_ready("s1", 1)
        svc.on_world_message(_replay(_tick(0, 0, 0)))
        svc.on_world_message(_replay(_accept(1, 0)))
        self.assertEqual(len(svc.on_world_message(_replay(_result(2)))), 1)
        # reconnect: the world gets a NEW session/generation; the stored record keeps its origin
        svc.set_ready("s2", 2)
        out = svc.on_world_message(_replay(_result(2), session="s2", generation=2))
        self.assertEqual(len(out), 1, "replayed result must be acknowledged again")
        self.assertEqual(out[0]["session"], "s2", "ACK must carry the active session, not the record's")
        self.assertEqual(out[0]["generation"], 2, "ACK must carry the active generation, not the record's")
        self.assertEqual(svc.journal.last_seq, 2)
        self.assertEqual(svc.journal.sim_ms, 200)

    def test_stale_envelope_is_rejected_and_never_journaled(self):
        svc = self._svc()
        svc.set_ready("s1", 1)
        svc.set_ready("s2", 2)
        with self.assertRaises(ProtocolError):
            svc.on_world_message(_replay(_tick(0, 0, 0), session="s1", generation=1))
        self.assertEqual(svc.journal.last_seq, -1, "a stale envelope must not be applied")
        # the same record with the active binding is fine
        self.assertEqual(svc.on_world_message(_replay(_tick(0, 0, 0), session="s2", generation=2)), [])
        self.assertEqual(svc.journal.last_seq, 0)

    def test_observe_never_changes_binding_and_malformed_observe_is_rejected(self):
        svc = self._svc()
        svc.set_ready("s1", 1)
        foreign = _obs()
        foreign["session"] = "s9"
        foreign["generation"] = 5
        with self.assertRaises(ProtocolError):
            svc.on_world_message(foreign)
        self.assertEqual((svc.session, svc.generation), ("s1", 1), "observe must not change the active binding")
        broken = {"v": 1, "type": "observe", "session": "s1", "generation": 1, "seq": 0}
        with self.assertRaises(contract.ContractError):
            svc.on_world_message(broken)
        self.assertEqual((svc.session, svc.generation), ("s1", 1))

    def test_sync_reconciles_until_confirmed(self):
        svc = self._svc()
        svc.set_ready("s1", 1)
        svc.on_world_message(_replay(_tick(0, 0, 0)))
        out = svc.request_sync(1)  # world has one more record than the service
        self.assertEqual(out[0]["type"], "reconcile")
        self.assertEqual(out[0]["after_seq"], 0)
        replies = svc.on_world_message(_replay(_tick(1, 100, 0)))
        self.assertEqual([r["ctl"] for r in replies], ["confirmed"])
        self.assertEqual(replies[0]["processed_seq"], 1)

    def test_generation_handover_is_explicit_and_monotonic(self):
        svc = self._svc()
        svc.set_ready("s1", 1)
        self.assertEqual(svc.advance_generation("s1", 2)["ctl"], "generation_ok")
        with self.assertRaises(ProtocolError):
            svc.advance_generation("s1", 4)
        with self.assertRaises(ProtocolError):
            svc.advance_generation("s9", 3)
        with self.assertRaises(ProtocolError):
            svc.on_world_message(_replay(_tick(0, 0, 0), session="s1", generation=1))
        self.assertEqual(svc.on_world_message(_replay(_tick(0, 0, 0), session="s1", generation=2)), [])

    def test_drop_ack_then_replay_acks_once_effect_stays_single(self):
        svc = self._svc(drop_acks=1)
        svc.set_ready("s1", 1)
        svc.on_world_message(_replay(_tick(0, 0, 0)))
        svc.on_world_message(_replay(_accept(1, 0)))
        self.assertEqual(svc.on_world_message(_replay(_result(2))), [], "the first ack is dropped")
        out = svc.on_world_message(_replay(_result(2)))
        self.assertEqual(len(out), 1)
        self.assertEqual((out[0]["type"], out[0]["op"]), ("ack", "o1"))
        self.assertEqual(svc.journal.last_seq, 2, "no duplicate effect/time")
        self.assertEqual(svc.journal.sim_ms, 200)

    def test_conflicting_replay_locks_and_empty_script_is_silent(self):
        svc = self._svc()
        svc.set_ready("s1", 1)
        svc.on_world_message(_replay(_tick(0, 0, 0)))
        with self.assertRaises(JournalError):
            svc.on_world_message(_replay(_tick(5, 100, 0)))  # seq gap -> lock
        self.assertTrue(svc.journal.locked)
        svc2 = self._svc("profile3", script="")
        svc2.set_ready("s1", 1)
        self.assertEqual(svc2.on_world_message(_obs()), [], "silence is a valid deterministic policy")


if __name__ == "__main__":
    unittest.main()
