#!/usr/bin/env python3
"""Real Developer Player: kill the peer AFTER first image chunk, before observe.
No motor reservation exists then. A new session must discard the partial image
and resume with a fresh genuine image, no old proposal/result, no permanent lock.
"""
import argparse
import json
import pathlib
import subprocess
import sys
import tempfile
import time
from player_probe import ROOT, records, wait_for


def main():
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--player",type=pathlib.Path,default=ROOT/"out/audit-player/Kakapo.app/Contents/MacOS/Kakapo")
    parser.add_argument("--revision",choices=("r1","r2"),default="r2")
    args=parser.parse_args()
    work=pathlib.Path(tempfile.mkdtemp(prefix="kakapo-image-disconnect-"))
    print("WORK",work,flush=True)
    run,profile=work/"run",work/"profile"
    world,life=run/"world_journal.jsonl",profile/"journal.jsonl"
    procs=[];logs=[]
    def start(command,name):
        f=(work/(name+".stdout")).open("wb");logs.append(f)
        p=subprocess.Popen(list(map(str,command)),stdout=f,stderr=subprocess.STDOUT);procs.append(p);return p
    def service(name):
        (run/"service.json").unlink(missing_ok=True)
        s=start([sys.executable,"-B",ROOT/"service/run_deterministic_service.py","--rundir",run,
                 "--profile-root",profile,"--world","alpha01","--revision",args.revision,
                 "--line","b1","--script","gehen:0.4,drehen:90"],name)
        wait_for(lambda:(run/"service.json").is_file(),10,"service info")
        return s
    def marker():
        try:return json.loads((run/"audit-image-window.json").read_text())
        except (FileNotFoundError,json.JSONDecodeError):return None
    report={}
    try:
        s=service("first")
        player=start([args.player.resolve(),"-batchmode","-logFile",work/"player.log",
                      "-kakapoRunDir",run,"-kakapoAudit","-kakapoAuditImageDisconnect"],"player")
        boundary=wait_for(marker,25,"partial image boundary")
        before=records(world)
        op=boundary["window_op"]
        assert boundary["point"]=="after-first-image-chunk" and boundary["running"]
        assert not any(r.get("op")==op for r in before), "unexpected reservation before complete observation"
        s.kill();assert s.wait(10)==-9
        # The reader sees real EOF/RST while main thread is frozen inside the
        # first-chunk fault hook. Resume the actual transfer on the dead socket.
        time.sleep(.25);(run/"audit-image-release").touch()
        s=service("second")
        wait_for(lambda:any(r["type"]=="result" for r in records(life)),30,"actual new result after peer kill")
        lr,wr=records(life),records(world)
        assert wr[:len(lr)]==lr and wr[:len(before)]==before
        assert not any(r.get("op")==op for r in wr), "old partial observe produced an effect"
        assert "WORLD_LINK_BLOCKED" not in (work/"player.log").read_text(errors="replace")
        assert "FRAME_OK" in (work/"second.stdout").read_text()
        assert player.poll() is None
        report={"status":"PASS","service_kill_exit":-9,"boundary":boundary,
                "world_records":len(wr),"life_records":len(lr),"result":next(r for r in lr if r["type"]=="result")}
    except BaseException as e:
        report={"status":"FAIL","error":repr(e)};raise
    finally:
        for p in reversed(procs):
            if p.poll() is None:
                p.terminate()
                try:p.wait(5)
                except subprocess.TimeoutExpired:p.kill();p.wait(5)
        for f in logs:f.close()
        (work/"report.json").write_text(json.dumps(report,indent=2)+"\n")
        print(json.dumps(report),flush=True)


if __name__=="__main__":main()
