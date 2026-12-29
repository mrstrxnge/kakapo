#!/usr/bin/env python3
"""Real Unity Player + real wire + optional fixture or independently running local model.

Fixture output explicitly scripts TEST decisions, not the resident policy. Real
mode sends only the verified own image to the user-selected local vision model.
Both modes use a fresh temporary profile and never install anything.
"""
import argparse
import base64
import hashlib
import json
import pathlib
import sqlite3
import struct
import subprocess
import sys
import tempfile
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from player_probe import ROOT, records, wait_for

sys.path.insert(0,str(ROOT/"service"))
from alpha_life.image_wire import check_png

SCRIPT = [
    {"kind":"gehen","distance_m":2}, {"kind":"gehen","distance_m":0.95},
    {"kind":"schauen","yaw_deg":0,"pitch_deg":-30},
    {"kind":"schauen","yaw_deg":0,"pitch_deg":-15}, {"kind":"interagieren"},
    {"kind":"drehen","degrees":180}, {"kind":"gehen","distance_m":0.4},
    {"kind":"interagieren"},
]


class Fixture:
    """A deliberately synthetic responder exercises full learning/recall/CAS;
    no such sequence exists in the actual resident service.
    """
    def __init__(self):
        self.images=[]
        self.stage=0
        self.post_restart=False
        self.observed_v2=False
        self.first_ids=[]
        self.previous_seen=set()
        self.fixture_steps=[]
        self.error=None

    def reply(self, request):
        content=request["messages"][-1]["content"]
        context=json.loads(content[0]["text"])
        png=base64.b64decode(content[1]["image_url"]["url"].split(",",1)[1],validate=True)
        width,height=struct.unpack_from(">II",png,16)
        check_png(png,width,height)
        assert (width,height)==(448,336)
        self.images.append(hashlib.sha256(png).hexdigest())
        ex=context["confirmed_own_experiences"]
        index=context["skill_index"]
        loaded=context["loaded_skill"]
        ids={e["id"] for e in ex}
        out={"seen":"Fixture: verified image received","action":None}
        reflection=context.get("mode")=="reflection"
        if reflection and self.stage<len(SCRIPT):
            return out
        if self.stage < len(SCRIPT):
            if self.stage == 0 or ids-self.previous_seen:
                self.previous_seen=ids
                self.stage+=1
                self.fixture_steps.append(SCRIPT[self.stage-1])
            out["action"]=SCRIPT[self.stage-1]
            return out
        # The eighth action has to really place the cube before a skill exists.
        interactions=[e for e in ex if e["action"]["kind"]=="interagieren" and e["status"]=="applied"]
        if not index:
            if len(interactions)<2 or [e["sensed"]["load"] for e in interactions[-2:]]!=["present","none"]:
                return out
            self.first_ids=[e["id"] for e in interactions[-2:]]
            out["learn"]={"op":"create","id":"fixture-method","base_version":0,
                          "title":"Fixture for local world interaction","trigger":"A similar test view",
                          "steps":["Look at the reachable surface","Try an interaction"],
                          "evidence":self.first_ids}
            return out
        version=index[0]["version"]
        if version==1:
            if loaded is None:
                out["recall"]="fixture-method"
                return out
            uses=[e for e in interactions if e["used_skill"]=={"id":"fixture-method","version":1}]
            if not uses:
                if not reflection:out.update(action={"kind":"interagieren"},use="fixture-method")
            else:
                out["learn"]={"op":"revise","id":"fixture-method","base_version":1,
                              "title":"Fixture: method checked again","trigger":"A similar test view",
                              "steps":["Use the recent verified view","Attempt a single local interaction"],
                              "evidence":[self.first_ids[-1],uses[-1]["id"]]}
            return out
        if version==2 and self.post_restart:
            self.observed_v2=True
            if loaded is None:
                out["recall"]="fixture-method"
            elif not reflection and not any(e["used_skill"]=={"id":"fixture-method","version":2} for e in ex):
                out.update(action={"kind":"interagieren"},use="fixture-method")
        return out


def main():
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--player",type=pathlib.Path,default=ROOT/"out/player/Kakapo.app/Contents/MacOS/Kakapo")
    parser.add_argument("--endpoint",help="real local vision endpoint; omit for fixture")
    parser.add_argument("--model")
    parser.add_argument("--seconds",type=int,default=90)
    args=parser.parse_args()
    if args.endpoint and not args.model:parser.error("--model required with real endpoint")
    if not args.player.is_file():parser.error("Player not built")
    work=pathlib.Path(tempfile.mkdtemp(prefix="kakapo-learning-probe-"))
    run,profile=work/"run",work/"profile"
    db=profile/"learning/learning.sqlite3"
    wj,lj=run/"world_journal.jsonl",profile/"journal.jsonl"
    fixture=None; http=None; procs=[];logs=[]
    print("WORK",work,flush=True)
    if not args.endpoint:
        fixture=Fixture()
        class Handler(BaseHTTPRequestHandler):
            def log_message(self,*_): pass
            def do_POST(self):
                try:
                    n=int(self.headers["Content-Length"])
                    assert 0<n<4*1024*1024
                    response=fixture.reply(json.loads(self.rfile.read(n)))
                    raw=json.dumps({"choices":[{"finish_reason":"stop",
                        "message":{"role":"assistant","content":json.dumps(response)}}]}).encode()
                    self.send_response(200);self.send_header("Content-Length",str(len(raw)));self.end_headers();self.wfile.write(raw)
                except Exception as exc:
                    fixture.error=repr(exc)
                    self.send_error(400)
        http=ThreadingHTTPServer(("127.0.0.1",0),Handler)
        threading.Thread(target=http.serve_forever,daemon=True).start()
        endpoint=f"http://127.0.0.1:{http.server_port}/v1/chat/completions"; model="fixture-not-an-llm"
    else:
        endpoint,model=args.endpoint,args.model

    def start(command,name):
        f=(work/(name+".stdout")).open("wb");logs.append(f)
        p=subprocess.Popen(list(map(str,command)),stdout=f,stderr=subprocess.STDOUT);procs.append(p);return p
    def service(name):
        (run/"service.json").unlink(missing_ok=True)
        options=["--min-call-seconds","0","--idle-sim-ms","0","--max-calls-minute","60"] if fixture else []
        s=start([sys.executable,"-B",ROOT/"service/run_learning_service.py","--rundir",run,
                 "--profile-root",profile,"--endpoint",endpoint,"--model",model,*options],name)
        wait_for(lambda:(run/"service.json").is_file(),15,"learning service ready")
        info=json.loads((run/"service.json").read_text())
        assert info["proposal_mode"]=="service", "must never allow synthetic test driver"
        return s
    def query(sql):
        if not db.exists():return []
        try:
            with sqlite3.connect(db.resolve().as_uri()+"?mode=ro",uri=True,timeout=.2) as c:
                return c.execute(sql).fetchall()
        except sqlite3.Error:
            return []
    def own_results():
        # Actual accepted actions are matched to the exact recorded proposal.
        decisions={(s,g,f,o):(base,pose,json.loads(a),json.loads(used) if used else None)
                   for s,g,f,o,base,pose,a,used in query("SELECT session,generation,frame,op,base_seq,pose_seq,action,used_skill FROM decisions WHERE action IS NOT NULL")}
        rows=records(lj); accepts={r["op"]:r for r in rows if r["type"]=="accept"}
        results=[]
        for r in rows:
            if r["type"]!="result":continue
            a=accepts[r["op"]]
            d=decisions.get((a["session"],a["generation"],a["frame"],a["op"]))
            if d and d[:3]==(a["base_seq"],a["pose_seq"],a["action"]):
                results.append({"seq":r["seq"],"action":a["action"],"status":r["status"],"sensed":r["sensed"],"used":d[3]})
        return results

    report={"mode":"synthetic policy fixture" if fixture else "real local vision model","work":str(work)}
    try:
        s=service("service-1")
        p=start([args.player.resolve(),"-batchmode","-logFile",work/"player.log","-kakapoRunDir",run],"player")
        if fixture:
            wait_for(lambda:query("SELECT version FROM skill_versions WHERE version=2"),120,"real skill v2")
            assert fixture.error is None,fixture.error
            first_results=own_results()
            pairs=[r for r in first_results if r["action"]["kind"]=="interagieren" and r["status"]=="applied"]
            assert [r["sensed"]["load"] for r in pairs[:3]]==["present","none","present"],pairs
            assert pairs[2]["used"]=={"id":"fixture-method","version":1}
            before=records(wj)
            # Kill only the learning service after an independent reader saw
            # committed v2; prove actual crash recovery, not an orderly save.
            fixture.post_restart=True
            s.kill()
            assert s.wait(10)==-9, "not a real service SIGKILL"
            report["service_kill_exit"]=-9
            s=service("service-2")
            wait_for(lambda: any(r["used"]=={"id":"fixture-method","version":2} for r in own_results()),
                     60,"reused persisted v2 after restart")
            assert fixture.observed_v2 and fixture.error is None
            assert records(wj)[:len(before)]==before
            versions=[json.loads(doc) for (doc,) in query("SELECT doc FROM skill_versions ORDER BY version")]
            assert [v["version"] for v in versions]==[1,2]
            report.update(versions=versions,verified_provider_images=len(fixture.images))
        else:
            start_time=time.monotonic()
            while time.monotonic()-start_time<args.seconds:
                if p.poll() is not None or s.poll() is not None:raise RuntimeError("Player/service stopped")
                time.sleep(.25)
            decisions=query("SELECT seen,action,image_sha256 FROM decisions ORDER BY rowid")
            report.update(valid_model_decisions=len(decisions),
                          model_samples=[{"seen":x[0],"action":json.loads(x[1]) if x[1] else None,"image_sha256":x[2]} for x in decisions[:4]],
                          skill_versions=len(query("SELECT version FROM skill_versions")))
            assert decisions,"no validated real model perception; inspect service log"
        life,world=records(lj),records(wj)
        assert life==world[:len(life)],"Core journal prefix divergence"
        report.update(status="PASS",world_records=len(world),life_records=len(life),own_results=own_results())
    except BaseException as exc:
        report.update(status="FAIL",error=repr(exc));raise
    finally:
        for p in reversed(procs):
            if p.poll() is None:
                p.terminate()
                try:p.wait(5)
                except subprocess.TimeoutExpired:p.kill();p.wait(5)
        for f in logs:f.close()
        if http:http.shutdown();http.server_close()
        (work/"report.json").write_text(json.dumps(report,indent=2)+"\n")
        print(json.dumps(report),flush=True)


if __name__=="__main__":main()
