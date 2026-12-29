"""Scripted provider fixtures; no claim that a real model learned these skills."""
import base64
import hashlib
import json
import sqlite3
import tempfile
import threading
import time
import unittest
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

from alpha_learning.policy import LearningService
from alpha_learning.experience import body_sense
from alpha_life.contract import Pose
from alpha_learning.provider import LocalVisionProvider, ProviderError, SingleFlight
from alpha_life.deterministic import DeterministicService
from test_service import synthetic_png, send_image, _replay


def tick():
    return {"v":1,"type":"tick","session":"s1","world":"alpha01","revision":"r2",
            "line":"b1","generation":1,"seq":0,"sim_ms":0,"from_ms":0}


class Fake:
    def __init__(self):
        self.replies = []
        self.inputs = []

    def complete(self, system, context, png, timeout):
        self.inputs.append((system,json.loads(context),png))
        if not self.replies:
            return '{"seen":"I see a scene","action":null}'
        response = self.replies.pop(0)
        return response if isinstance(response,str) else json.dumps(response)


INTERACT = {"kind":"interagieren"}
WALK = {"kind":"gehen","distance_m":0.4}


def response(action=None, **extra):
    return {"seen":"A shape in my own view","action":action,**extra}


def mutate(op="create", version=0, ids=(2,4)):
    return {"op":op,"id":"local-experiment","base_version":version,
            "title":"Test observation","trigger":"A similar situation",
            "steps":["Look carefully","Try a limited action"],"evidence":list(ids)}


class LearningTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.root = Path(self.temp.name)/"profile"
        self.fake = Fake()
        self.s = LearningService(self.root,"alpha01","r2","b1",self.fake,
                                 request_timeout=1,min_call_seconds=0,idle_sim_ms=0,max_calls_minute=60)
        self.n = 0
        self.ready(self.s)

    def tearDown(self):
        self.s.close_learning()
        self.temp.cleanup()

    def ready(self,s,session="s1",generation=1,initial=True):
        s.on_begin(session,generation)
        if initial:
            s.on_world_message(_replay(tick(),session,generation),session,generation)
        offer=s.make_offer()
        s.on_sync(session,generation,offer["processed_seq"],offer["sim_ms"],offer["open_op"])
        s.on_ready(session,generation)

    def observe(self, reply, *, session=None, generation=None):
        self.n+=1
        self.fake.replies.append(reply)
        s=self.s
        obs={"v":1,"type":"observe","session":session or s.session,"world":"alpha01",
             "revision":"r2","line":"b1","generation":generation or s.generation,
             "seq":s.journal.last_seq,"frame":"f"+str(self.n),"op":"o"+str(self.n),
             "pose_seq":self.n+1,"sim_ms":s.journal.sim_ms,"remaining_ms":8000,
             "image":{"format":"png","width":448,"height":336}}
        png=synthetic_png(448,336)
        send_image(s,obs,png)
        return obs,s.on_world_message(obs,s.session,s.generation),png

    def complete(self, obs, action, status="applied", load="none", contact=True, duplicate=False):
        s=self.s
        accept={**{k:obs[k] for k in ("v","session","world","revision","line","generation","frame","op","pose_seq")},
                "type":"accept","seq":s.journal.last_seq+1,"base_seq":obs["seq"],
                "sim_ms":s.journal.sim_ms,"from_ms":s.journal.sim_ms,"action":action}
        s.on_world_message(_replay(accept,s.session,s.generation),s.session,s.generation)
        result={**{k:accept[k] for k in ("v","session","world","revision","line","generation","frame","op","base_seq")},
                "type":"result","seq":s.journal.last_seq+1,"status":status,
                "sim_ms":s.journal.sim_ms+20,"from_ms":s.journal.sim_ms,
                "pose_seq":accept["pose_seq"]+1,"sensed":{"contact":contact,"load":load}}
        self.assertEqual(s.on_world_message(_replay(result,s.session,s.generation),s.session,s.generation)[0]["type"],"ack")
        if duplicate:
            self.assertEqual(s.on_world_message(_replay(result,s.session,s.generation),s.session,s.generation)[0]["type"],"ack")
        return result["seq"]

    def experience(self, action=INTERACT, **outcome):
        obs,out,png=self.observe(response(action))
        self.assertEqual(out[0]["action"],action)
        return self.complete(obs,action,**outcome)

    def context(self):
        return self.fake.inputs[-1][1]

    def test_exact_png_no_world_metadata_or_preinstalled_skills(self):
        obs,out,png=self.observe(response(WALK))
        self.assertEqual(out[0]["frame"],obs["frame"])
        self.assertEqual(out[0]["base_seq"],obs["seq"])
        self.assertEqual(self.fake.inputs[-1][2],png)
        self.assertEqual(self.context()["skill_index"],[])
        self.assertEqual(self.context()["confirmed_own_experiences"],[])
        self.assertNotIn("cube",self.fake.inputs[-1][0].lower())
        self.assertEqual(self.s.proposal_mode,"service")
        row=self.s.learning_store.db.execute("SELECT image_sha256 FROM decisions").fetchone()
        self.assertEqual(row[0],hashlib.sha256(png).hexdigest())
        self.complete(obs,WALK,duplicate=True)
        self.observe(response())
        facts=self.context()["confirmed_own_experiences"]
        self.assertEqual(len(facts),1)
        self.assertEqual(facts[0]["status"],"applied")
        self.assertNotIn("pose",facts[0])
        self.assertNotIn("world",facts[0])

    def test_learning_recall_use_revision_restart_retirement(self):
        a=self.experience(load="present")
        b=self.experience(status="no_effect",load="present")
        self.observe(response(learn=mutate(ids=(a,b))))
        store=self.s.learning_store
        self.assertEqual(store.current("local-experiment")["version"],1)
        self.assertIn("image_sha256",store.current("local-experiment")["authored"])
        self.observe(response(recall="local-experiment"))
        self.assertIsNone(self.context()["loaded_skill"])
        obs,out,_=self.observe(response(INTERACT,use="local-experiment"))
        self.assertEqual(self.context()["loaded_skill"]["version"],1)
        self.assertEqual(out[0]["action"],INTERACT)
        c=self.complete(obs,INTERACT,status="applied",load="none")
        self.observe(response(learn=mutate("revise",1,(b,c))))
        self.assertEqual(store.current("local-experiment")["version"],2)
        self.assertEqual(store.db.execute("SELECT COUNT(*) FROM skill_versions").fetchone()[0],2)
        self.assertEqual(self.context()["confirmed_own_experiences"][-1]["used_skill"],{"id":"local-experiment","version":1})
        self.s.close_learning()
        self.s=LearningService(self.root,"alpha01","r2","b1",self.fake,
                               request_timeout=1,min_call_seconds=0,idle_sim_ms=0)
        self.ready(self.s,"s2",2,False)
        self.observe(response(recall="local-experiment"))
        self.assertEqual(self.context()["skill_index"][0]["version"],2)
        self.assertEqual(len(self.context()["confirmed_own_experiences"]),3)
        obs,out,_=self.observe(response(INTERACT,use="local-experiment"))
        d=self.complete(obs,INTERACT,status="no_effect",load="none")
        self.observe(response(learn={"op":"retire","id":"local-experiment","base_version":2,
                                     "reason":"The newer outcome did not support it","evidence":[d]}))
        self.assertEqual(self.s.learning_store.index(),[])
        self.assertEqual(self.s.learning_store.current("local-experiment",allow_retired=True)["version"],3)
        self.assertEqual(self.s.learning_store.db.execute("SELECT COUNT(*) FROM skill_versions").fetchone()[0],3)

    def test_proposed_or_foreign_action_is_not_experience(self):
        self.observe(response(INTERACT))  # never accepted; not an experience
        obs,out,_=self.observe(response(INTERACT))
        # Core accepts a physically valid *different* action in this test fixture.
        # It is deliberately not the learning policy's proposal.
        self.complete(obs,WALK)
        self.observe(response(learn=mutate(ids=(1,2))))
        self.assertEqual(self.context()["confirmed_own_experiences"],[])
        self.assertEqual(self.s.learning_store.index(),[])

    def test_reflection_after_evidence_creates_own_skill_without_physical_action(self):
        self.s.learning_policy.reflection_after=2
        a=self.experience();b=self.experience()
        self.assertEqual(self.observe(response(learn=mutate(ids=(a,b))))[1],[])
        self.assertEqual(self.context()["mode"],"reflection")
        self.assertEqual(self.s.learning_store.current("local-experiment")["version"],1)
        self.observe(response())
        self.assertEqual(self.context()["mode"],"decision")

    def test_reflection_can_decline_and_never_emit_a_motor_proposal(self):
        self.s.learning_policy.reflection_after=2
        self.experience();self.experience()
        self.assertEqual(self.observe(response(WALK))[1],[])
        self.assertEqual(self.context()["mode"],"reflection")
        self.assertEqual(self.s.learning_store.index(),[])
        self.observe(response())
        self.assertEqual(self.context()["mode"],"decision")

    def test_silent_own_perception_is_remembered_but_not_physical_evidence(self):
        self.observe({"seen":"An untested visual impression","action":None})
        self.observe(response())
        self.assertEqual(self.context()["recent_unverified_visual_interpretations"][-1]["seen_hypothesis"],
                         "An untested visual impression")
        self.assertEqual(self.context()["confirmed_own_experiences"],[])

    def test_missing_duplicate_and_future_evidence_rejected(self):
        a=self.experience()
        before=self.s.learning_store.db.execute("SELECT COUNT(*) FROM decisions").fetchone()[0]
        for ids in ((a,a),(a,a+1000),(a,)):
            self.assertEqual(self.observe(response(WALK,learn=mutate(ids=ids)))[1],[])
        self.assertEqual(self.s.learning_store.index(),[])
        self.assertEqual(self.s.learning_store.db.execute("SELECT COUNT(*) FROM decisions").fetchone()[0],before)

    def test_unloaded_or_stale_revision_and_reuse_rejected(self):
        a=self.experience();b=self.experience()
        self.observe(response(learn=mutate(ids=(a,b))))
        c=self.experience()
        self.assertEqual(self.observe(response(learn=mutate("revise",1,(b,c))))[1],[])
        self.assertEqual(self.observe(response(WALK,use="local-experiment"))[1],[])
        self.observe(response(recall="local-experiment"))
        self.assertEqual(self.observe(response(learn=mutate("revise",0,(b,c))))[1],[])
        self.assertEqual(self.observe(response(learn=mutate("revise",1,(a,b))))[1],[])
        self.assertEqual(self.s.learning_store.current("local-experiment")["version"],1)

    def test_skill_mutation_rolls_back_with_duplicate_decision(self):
        a=self.experience();b=self.experience()
        obs,_,png=self.observe(response())
        policy=self.s.learning_policy
        before=self.s.learning_store.db.execute("SELECT COUNT(*) FROM decisions").fetchone()[0]
        with self.assertRaises(sqlite3.IntegrityError):
            self.s.learning_store.record_decision(obs,hashlib.sha256(png).hexdigest(),
                "A duplicate frame",None,None,mutate(ids=(a,b)),policy.index.references(),None)
        self.assertEqual(self.s.learning_store.index(),[])
        self.assertEqual(self.s.learning_store.db.execute("SELECT COUNT(*) FROM decisions").fetchone()[0],before)

    def test_late_model_cannot_write_memory_or_action(self):
        done=threading.Event()
        class Slow:
            def complete(self,*_):
                done.wait(1)
                return json.dumps(response(WALK))
        self.s.learning_policy.flight=SingleFlight(Slow())
        self.s.learning_policy.request_timeout=.10
        try:
            self.assertEqual(self.observe(response(WALK))[1],[])
        finally:
            done.set()
        time.sleep(.02)
        self.assertEqual(self.s.learning_store.db.execute("SELECT COUNT(*) FROM decisions").fetchone()[0],0)

    def test_no_arbitrary_actions_extra_fields_or_duplicate_json(self):
        for raw in (response({"kind":"shell","command":"ls"}),
                    response({"kind":"gehen","distance_m":2.1}),
                    response({"kind":"interagieren","object":"hidden-id"}),
                    response(WALK,op="forged"),
                    '{"seen":"x","action":null,"action":{"kind":"interagieren"}}',
                    '{"seen":"x","action":{"kind":"gehen","distance_m":NaN}}'):
            self.assertEqual(self.observe(raw)[1],[])
        self.assertEqual(self.s.learning_store.db.execute("SELECT COUNT(*) FROM decisions").fetchone()[0],0)

    def test_model_rate_limit_is_not_a_physics_tick_loop(self):
        self.s.learning_policy.max_calls_minute=1
        self.observe(response())
        self.observe(response(WALK))
        self.assertEqual(len(self.fake.inputs),1)

    def test_lost_store_does_not_reset_or_block_core_replay(self):
        self.experience()
        self.s.close_learning()
        path=self.root/"learning"/"learning.sqlite3"
        path.unlink()
        self.s=LearningService(self.root,"alpha01","r2","b1",self.fake)
        self.assertIsNone(self.s.learning_policy)
        self.assertIn("missing",self.s.learning_fault)
        self.ready(self.s,"s2",2,False)
        self.assertEqual(self.observe(response(WALK))[1],[])
        self.assertFalse(path.exists())
        self.assertEqual(self.s.journal.last_seq,2)

    def test_corrupt_skill_evidence_locks_only_learning_policy(self):
        a=self.experience();b=self.experience()
        self.observe(response(learn=mutate(ids=(a,b))))
        store=self.s.learning_store
        doc=store.current("local-experiment")
        doc["evidence"][0]["result_sha256"]="0"*64
        with store.db:
            store.db.execute("UPDATE skill_versions SET doc=?",(json.dumps(doc),))
        self.assertEqual(self.observe(response(WALK))[1],[])
        self.assertIsNotNone(self.s.learning_policy.fault)
        self.assertFalse(self.s.journal.locked)
        self.assertEqual(self.s.journal.last_seq,4)

    def test_live_cognitive_db_exchange_fails_closed(self):
        self.experience()
        path=self.s.learning_store.path
        moved=path.with_name("orphan.sqlite3")
        path.rename(moved)
        path.write_bytes(moved.read_bytes())
        self.assertEqual(self.observe(response(WALK))[1],[])
        self.assertIsNotNone(self.s.learning_policy.fault)
        self.assertFalse(self.s.journal.locked)

    def test_existing_synthetic_biography_not_adopted(self):
        path=Path(self.temp.name)/"old"
        deterministic=DeterministicService(path,"alpha01","r2","b1",[])
        self.ready(deterministic)
        deterministic.journal.close()
        other=LearningService(path,"alpha01","r2","b1",self.fake)
        try:
            self.assertIsNone(other.learning_policy)
            self.assertIn("nonempty existing profile",other.learning_fault)
            self.assertFalse((path/"learning"/"learning.sqlite3").exists())
            self.assertEqual(other.journal.last_seq,0)
        finally:
            other.close_learning()


class BodySenseTests(unittest.TestCase):
    def test_only_relative_measured_body_deltas_no_absolute_pose(self):
        start=Pose(100,10,-70,90,20,-10)
        end=Pose(100.4,10.05,-70.2,100,30,-15)
        sense=body_sense(start,end)
        self.assertEqual(sense["head_yaw_deg"],30)
        self.assertEqual(sense["confirmed_net_delta"],{
            "forward_m":0.4,"side_m":0.2,"vertical_m":0.05,
            "body_turn_deg":10,"head_yaw_change_deg":10,"head_pitch_change_deg":-5})
        self.assertEqual(body_sense(None,end),{"head_yaw_deg":30,"head_pitch_deg":-15})
        self.assertIsNone(body_sense(start,None))


class ProviderTests(unittest.TestCase):
    def test_loopback_and_image_request(self):
        received=[]
        class HTTP(BaseHTTPRequestHandler):
            def log_message(self,*_): pass
            def do_POST(self):
                received.append(json.loads(self.rfile.read(int(self.headers["Content-Length"]))))
                raw=json.dumps({"choices":[{"finish_reason":"stop",
                         "message":{"role":"assistant","content":json.dumps(response())}}]}).encode()
                self.send_response(200);self.send_header("Content-Length",str(len(raw)));self.end_headers();self.wfile.write(raw)
        server=ThreadingHTTPServer(("127.0.0.1",0),HTTP)
        worker=threading.Thread(target=server.serve_forever,daemon=True);worker.start()
        try:
            provider=LocalVisionProvider(f"http://127.0.0.1:{server.server_port}/v1/chat/completions","fixture")
            png=synthetic_png(16,16)
            self.assertEqual(json.loads(provider.complete("system","context",png,1)),response())
            data=received[0]["messages"][1]["content"][1]["image_url"]["url"]
            self.assertEqual(base64.b64decode(data.split(",",1)[1]),png)
            self.assertEqual(received[0]["model"],"fixture")
            self.assertEqual(received[0]["response_format"]["schema"]["required"],["seen","action"])
            self.assertFalse(received[0]["response_format"]["schema"]["additionalProperties"])
        finally:
            server.shutdown();server.server_close();worker.join(1)
        for url in ("https://example.com/v1/chat/completions","http://localhost:80/v1/chat/completions",
                    "http://127.0.0.1:80@evil.example/v1/chat/completions","http://127.0.0.1:80/extra"):
            with self.assertRaises(ValueError):
                LocalVisionProvider(url,"fixture")

    def test_hard_timeout_discards_late_worker_and_prevents_parallel_calls(self):
        done=threading.Event()
        started=[]
        class Slow:
            def complete(self,*_):
                started.append(1)
                done.wait(1)
                return json.dumps(response(WALK))
        flight=SingleFlight(Slow())
        t=time.monotonic()
        try:
            with self.assertRaises(ProviderError): flight.call("s","c",b"x",.1)
            self.assertLess(time.monotonic()-t,.4)
            with self.assertRaises(ProviderError): flight.call("s","c",b"x",.1)
            self.assertEqual(len(started),1)
        finally:
            done.set()


if __name__=="__main__":
    unittest.main()
