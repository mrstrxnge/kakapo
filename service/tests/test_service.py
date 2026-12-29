import json
import base64
import hashlib
import struct
import zlib
import os
import sys
import socket
import threading
import tempfile
import unittest
from pathlib import Path

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from alpha_life.deterministic import DeterministicService, parse_script  # noqa: E402
from alpha_life.journal import JournalError  # noqa: E402
from run_deterministic_service import TailTestService  # noqa: E402


def _tick(seq, sim, frm):
    return {"v": 1, "type": "tick", "session": "s1", "world": "alpha01", "revision": "r1", "line": "b1",
            "generation": 1, "seq": seq, "sim_ms": sim, "from_ms": frm}


def _replay(record, session=None, generation=None):
    return {"v": 1, "type": "replay", "session": session or record["session"], "world": record["world"],
            "revision": record["revision"], "line": record["line"], "generation": generation or record["generation"],
            "record": record}


def synthetic_png(w, h):
    def chunk(kind, data):
        return struct.pack(">I", len(data)) + kind + data + struct.pack(">I", zlib.crc32(kind+data)&0xffffffff)
    return (b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB",w,h,8,2,0,0,0))
            + chunk(b"IDAT",zlib.compress((b"\x00"+b"\x00\x00\x00"*w)*h))+chunk(b"IEND",b""))


def send_image(svc, observe, png=None):
    png = synthetic_png(observe["image"]["width"],observe["image"]["height"]) if png is None else png
    binding = {k:observe[k] for k in ("session","generation","frame")}
    meta = {"ctl":"image_begin",**binding, **{k:observe[k] for k in ("op","seq","pose_seq","sim_ms")},
            "width":observe["image"]["width"],"height":observe["image"]["height"],
            "length":len(png),"sha256":hashlib.sha256(png).hexdigest()}
    svc.image_wire.begin(meta,svc.journal.last_seq)
    for i in range(0,len(png),3072):
        svc.image_wire.chunk({"ctl":"image_chunk",**binding,"offset":i,"data":base64.b64encode(png[i:i+3072]).decode()})


class TailScriptTests(unittest.TestCase):
    def test_setup_prefix_never_repeats(self):
        with tempfile.TemporaryDirectory() as work:
            s=TailTestService(Path(work)/"profile","alpha01","r1","b1",
                              parse_script("gehen:0.4,drehen:90,interagieren"),repeat_from=2)
            try:
                obs={"session":"s1","generation":1,"frame":"f1","pose_seq":1,"op":"o1","seq":0}
                actions=[s._propose_for(obs,b"")[0]["action"]["kind"] for _ in range(8)]
                self.assertEqual(actions,["gehen","drehen"]+["interagieren"]*6)
            finally:s.journal.close()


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

    def _ready(self, svc, session="s1", generation=1, initial=True):
        svc.on_begin(session, generation)
        if initial:
            svc.on_world_message(_replay(_tick(0, 0, 0), session, generation), session, generation)
        offer = svc.make_offer()
        synced = svc.on_sync(session, generation, offer["processed_seq"], offer["sim_ms"], offer["open_op"])
        self.assertEqual(synced["processed_seq"], svc.journal.last_seq)
        svc.on_ready(session, generation)

    def test_full_cycle_offer_observe_propose_result_ack(self):
        svc = self.service
        offer = svc.make_offer()
        self.assertEqual(offer["processed_seq"], -1)
        self.assertEqual(offer["open_op"], None)
        self.assertEqual(offer["profile_key"], svc.journal.profile_key)

        # start tick replay
        self._ready(svc)
        self.assertEqual(svc.journal.last_seq, 0)

        observe = {"v": 1, "type": "observe", "session": "s1", "world": "alpha01", "revision": "r1", "line": "b1",
                   "generation": 1, "seq": 0, "frame": "f1", "pose_seq": 1, "op": "o1", "sim_ms": 0,
                   "remaining_ms": 8000, "image": {"format": "png", "width": 448, "height": 336}}
        send_image(svc, observe)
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
        self._ready(svc)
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
            self._ready(svc)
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
        self._ready(svc)
        bad = _tick(5, 100, 0)  # seq gap -> conflict
        with self.assertRaises(JournalError):
            svc.on_world_message(_replay(bad), "s1", 1)
        self.assertTrue(svc.journal.locked)
        self.assertEqual(svc.errors, 1)

    def test_reconnect_ack_uses_current_outer_binding(self):
        svc = self.service
        self._ready(svc)
        observe = {"session": "s1", "generation": 1, "seq": 0, "frame": "f1", "pose_seq": 1, "op": "o1"}
        svc.on_world_message(_replay(self._accept_via(observe)), "s1", 1)
        result = {"v": 1, "type": "result", "session": "s1", "world": "alpha01", "revision": "r1", "line": "b1",
                  "generation": 1, "frame": "f1", "op": "o1", "seq": 2, "status": "applied", "sim_ms": 200,
                  "sensed": {}, "pose_seq": 9, "base_seq": 0, "from_ms": 0}
        svc.on_world_message(_replay(result), "s1", 1)
        svc.phase, svc.session, svc.generation = "unbound", None, None
        self._ready(svc, "s2", 2, initial=False)
        ack = svc.on_world_message(_replay(result, "s2", 2), "s2", 2)[0]
        self.assertEqual((ack["session"], ack["generation"]), ("s2", 2))
        self.assertEqual((svc.journal.last_seq, svc.journal.sim_ms), (2, 200))

    def test_stale_replay_cannot_write(self):
        svc = self.service
        self._ready(svc)
        with self.assertRaises(ValueError):
            svc.on_world_message(_replay(_tick(1, 100, 0), "old", 9), "s1", 1)
        self.assertEqual(svc.journal.last_seq, 0)

    def test_malformed_or_foreign_observe_cannot_change_session(self):
        svc = self.service
        self._ready(svc)
        with self.assertRaises(ValueError):
            svc.on_world_message({"type":"observe","session":"foreign","generation":9,
                "seq":0,"frame":"f1","pose_seq":2,"op":"o9"}, "s1", 1)
        self.assertEqual((svc.session, svc.generation), ("s1", 1))
        self.assertEqual(svc.journal.last_seq, 0)

    def test_observe_requires_sync_and_exact_durable_state(self):
        svc = self.service
        svc.on_begin("s1", 1)
        with self.assertRaises(ValueError):
            svc.on_ready("s1", 1)
        with self.assertRaises(ValueError):
            svc.on_sync("s1",1,0,0,None)
        self.assertEqual(svc.on_sync("s1",1,-1,0,None)["processed_seq"],-1)
        svc.on_ready("s1",1)
        self.assertEqual(svc.phase,"ready")

    def test_socket_requires_auth_begin_sync_then_ready_and_rejects_stale_envelope(self):
        svc = self.service
        peer, client = socket.socketpair()
        thread = threading.Thread(target=svc.serve_connection, args=(peer,), daemon=True)
        client.settimeout(3)
        thread.start()
        stream = client.makefile("rb")
        def send(obj):
            client.sendall((json.dumps(obj) + "\n").encode())
        def receive():
            return json.loads(stream.readline())
        try:
            send({"ctl":"auth","token":svc.token,"wire_version":1})
            self.assertEqual(receive()["ctl"],"hello")
            send({"ctl":"begin","session":"s1","generation":1})
            send(_replay(_tick(0,0,0)))
            send({"ctl":"sync","session":"s1","generation":1,
                  "processed_seq":0,"sim_ms":0,"open_op":None})
            self.assertEqual(receive()["ctl"],"synced")
            send({"ctl":"ready","session":"s1","generation":1})
            send(_replay(_tick(1,100,0),"old",9))
            self.assertEqual(receive()["ctl"],"error")
            self.assertEqual(stream.readline(), b"")
            self.assertEqual(svc.journal.last_seq,0)
        finally:
            stream.close()
            client.close()
            thread.join(3)

    def test_wire_version_must_match_before_handshake(self):
        svc=self.service
        for version in (None, 0, 2, True, "1"):
            with self.subTest(version=version):
                peer,client=socket.socketpair();client.settimeout(3)
                thread=threading.Thread(target=svc.serve_connection,args=(peer,),daemon=True);thread.start()
                try:
                    auth={"ctl":"auth","token":svc.token}
                    if version is not None:auth["wire_version"]=version
                    client.sendall((json.dumps(auth)+"\n").encode())
                    stream=client.makefile("rb")
                    self.assertEqual(json.loads(stream.readline())["ctl"],"error")
                    self.assertEqual(stream.readline(),b"");stream.close()
                finally:client.close();thread.join(3)
        self.assertEqual(svc.journal.last_seq,-1)

    def test_socket_oversized_line_discards_whole_connection(self):
        svc = self.service
        peer, client = socket.socketpair()
        client.settimeout(3)
        thread = threading.Thread(target=svc.serve_connection, args=(peer,), daemon=True)
        thread.start()
        try:
            # Even a valid-looking JSON tail after an oversized frame must not be interpreted.
            try:
                client.sendall(b"x"*65536 + json.dumps({"ctl":"auth","token":svc.token}).encode() + b"\n")
            except OSError:
                pass
            try:
                data = client.recv(4096)
            except (ConnectionResetError, BrokenPipeError):
                data = b""
            self.assertEqual(data,b"")
            self.assertEqual(svc.journal.last_seq,-1)
        finally:
            client.close()
            thread.join(3)

    def test_tick_with_measured_pose_round_trips_and_survives_reload(self):
        svc = self.service
        self._ready(svc)
        tick = _tick(1,100,0)
        tick["pose_seq"] = 6
        tick["pose"] = {"x":0.0,"y":0.0,"z":-1.6,"body_yaw_deg":0.0,
                        "head_yaw_deg":0.0,"head_pitch_deg":0.0}
        svc.on_world_message(_replay(tick),"s1",1)
        self.assertAlmostEqual(svc.journal.record_at(1).pose.z,-1.6)
        svc.journal.close()
        from alpha_life.journal import LifeJournal
        with LifeJournal.load(svc.journal.root) as recovered:
            self.assertEqual(recovered.record_at(1).pose_seq,6)
            self.assertAlmostEqual(recovered.record_at(1).pose.z,-1.6)
            self.assertEqual(recovered.sim_ms,100)

    def test_image_required_one_shot_and_bound(self):
        svc=self.service; self._ready(svc)
        obs={"v":1,"type":"observe","session":"s1","world":"alpha01","revision":"r1","line":"b1","generation":1,
             "seq":0,"frame":"f1","pose_seq":1,"op":"o1","sim_ms":0,"remaining_ms":8000,"image":{"format":"png","width":448,"height":336}}
        with self.assertRaises(ValueError):svc.on_world_message(obs,"s1",1)
        send_image(svc,obs)
        wrong=dict(obs,pose_seq=2)
        with self.assertRaises(ValueError):svc.on_world_message(wrong,"s1",1)
        self.assertEqual(svc.frames_received,0)
        send_image(svc,obs)
        self.assertEqual(len(svc.on_world_message(obs,"s1",1)),1)
        self.assertEqual(svc.frames_received,1)
        with self.assertRaises(ValueError):svc.on_world_message(obs,"s1",1)

    def test_bad_image_hash_dimensions_and_oversize(self):
        svc=self.service; self._ready(svc)
        obs={"v":1,"type":"observe","session":"s1","world":"alpha01","revision":"r1","line":"b1","generation":1,
             "seq":0,"frame":"f1","pose_seq":1,"op":"o1","sim_ms":0,"remaining_ms":8000,"image":{"format":"png","width":448,"height":336}}
        send_image(svc,obs,synthetic_png(16,16))
        with self.assertRaises(ValueError):svc.on_world_message(obs,"s1",1)
        send_image(svc,obs);svc.image_wire.data[-1]^=1
        with self.assertRaises(ValueError):svc.on_world_message(obs,"s1",1)
        send_image(svc,obs); meta=dict(svc.image_wire.meta,length=2*1024*1024+1);svc.image_wire.reset()
        with self.assertRaises(ValueError):svc.image_wire.begin(meta,0)
        self.assertEqual(svc.frames_received,0)

    def test_image_chunk_order_and_crc_and_timeout(self):
        from alpha_life.image_wire import check_png
        svc=self.service; self._ready(svc)
        obs={"v":1,"type":"observe","session":"s1","world":"alpha01","revision":"r1","line":"b1","generation":1,
             "seq":0,"frame":"f1","pose_seq":1,"op":"o1","sim_ms":0,"remaining_ms":8000,"image":{"format":"png","width":448,"height":336}}
        send_image(svc,obs);meta=svc.image_wire.meta;svc.image_wire.reset();svc.image_wire.begin(meta,0)
        with self.assertRaises(ValueError):svc.image_wire.chunk({"ctl":"image_chunk","session":"s1","generation":1,"frame":"f1","offset":1,"data":"AAAA"})
        with self.assertRaises(ValueError):svc.on_world_message(obs,"s1",1)
        bad=bytearray(synthetic_png(448,336));bad[-1]^=1
        with self.assertRaises(ValueError):check_png(bytes(bad),448,336)
        send_image(svc,obs);svc.image_wire.deadline=0
        with self.assertRaises(ValueError):svc.on_world_message(obs,"s1",1)

    def test_empty_script_stays_silent(self):
        root = Path(self.tmp.name)
        svc = DeterministicService(root / "profile3", "alpha01", "r1", "b1", parse_script(""))
        try:
            self._ready(svc)
            observe = {"v": 1, "type": "observe", "session": "s1", "world": "alpha01", "revision": "r1", "line": "b1",
                       "generation": 1, "seq": 0, "frame": "f1", "pose_seq": 1, "op": "o1", "sim_ms": 0,
                       "remaining_ms": 8000, "image": {"format": "png", "width": 448, "height": 336}}
            send_image(svc, observe)
            self.assertEqual(svc.on_world_message(observe, "s1", 1), [], "silence is a valid deterministic policy")
        finally:
            svc.journal.close()


if __name__ == "__main__":
    unittest.main()
