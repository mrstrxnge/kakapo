#!/usr/bin/env python3
"""Real Release Player storage sabotage in fresh temporary test profiles only.
Rename/replace, delete or rewrite same-length journal. World must fail closed.
"""
import argparse
import json
import pathlib
import shutil
import subprocess
import sys
import tempfile
import time
from player_probe import ROOT, records, wait_for


def scenario(executable, case, work, revision):
    work.mkdir(); run=work/'run'; profile=work/'profile';procs=[];logs=[]
    world=run/'world_journal.jsonl'; life=profile/'journal.jsonl'; log=work/'player-unity.log'
    def start(args,name):
        f=(work/(name+'.stdout')).open('wb');logs.append(f);p=subprocess.Popen(list(map(str,args)),stdout=f,stderr=subprocess.STDOUT);procs.append(p);return p
    try:
        start([sys.executable,'-B',ROOT/'service/run_deterministic_service.py','--rundir',run,'--profile-root',profile,'--world','alpha01','--revision',revision,'--line','b1','--script','gehen:0.4,drehen:90'],'service')
        wait_for(lambda:(run/'service.json').exists(),10,'service info')
        player=start([executable,'-batchmode','-logFile',log,'-kakapoRunDir',run],'player')
        wait_for(lambda:world.exists() and world.stat().st_size>5000,15,'world progress')
        moved=run/'moved-world.jsonl'
        if case in ('replace','remove'):
            world.rename(moved)
            if case=='replace':shutil.copyfile(moved,world)
        else:
            # Modify an existing byte without changing file length or inode; no user data.
            with world.open('r+b') as f:f.seek(1); f.write(b'X'); f.flush()
        wait_for(lambda:log.exists() and 'WORLD_LINK_BLOCKED:' in log.read_text(errors='replace'),5,'storage lock')
        time.sleep(.3); a=len(records(life));size=moved.stat().st_size if moved.exists() else world.stat().st_size
        time.sleep(1.0);b=len(records(life));after=moved.stat().st_size if moved.exists() else world.stat().st_size
        assert a==b and size==after and player.poll() is None,'commits continued or Player exited'
        if case=='remove':assert not world.exists(),'missing journal recreated'
        reason=next(x for x in log.read_text(errors='replace').splitlines() if 'WORLD_LINK_BLOCKED:' in x)
        return {'case':case,'status':'PASS','stable_service_records':b,'stable_owned_bytes':after,'diagnostic':reason}
    finally:
        for p in reversed(procs):
            if p.poll() is None:p.terminate()
            try:p.wait(5)
            except subprocess.TimeoutExpired:p.kill();p.wait()
        for f in logs:f.close()


def main():
    ap=argparse.ArgumentParser();ap.add_argument('--player',type=pathlib.Path,default=ROOT/'out/player/Kakapo.app/Contents/MacOS/Kakapo'); ap.add_argument('--revision', choices=('r1','r2'), default='r2'); args=ap.parse_args()
    if not args.player.is_file():ap.error('Release Player missing')
    work=pathlib.Path(tempfile.mkdtemp(prefix='kakapo-storage-probe-'));print('WORK',work,flush=True); report=[]
    try:
        for case in ('replace','remove','same-size-edit'):
            try:row=scenario(args.player.resolve(),case,work/case,args.revision)
            except Exception as e:row={'case':case,'status':'FAIL','error':repr(e)}
            report.append(row);print(json.dumps(row),flush=True)
    finally:(work/'report.json').write_text(json.dumps(report,indent=2)+'\n')
    if not all(r['status']=='PASS' for r in report):sys.exit(1)

if __name__=='__main__':main()
