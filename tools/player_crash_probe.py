#!/usr/bin/env python3
"""Real Development Player SIGKILL at four opt-in, exact motor/journal boundaries.
Build with KAKAPO_DEVELOPMENT_AUDIT=1; never run against an existing profile.
"""
import argparse
import json
import pathlib
import subprocess
import sys
import tempfile
import time
from player_probe import ROOT, records, wait_for

POINTS = ('before-motor', 'during-motion', 'after-effect', 'after-commit')

def scenario(executable, point, work, revision):
    work.mkdir(); run, profile = work/'run', work/'profile'
    world_j, life_j = run/'world_journal.jsonl', profile/'journal.jsonl'
    procs, logs = [], []
    def start(args, name):
        log = (work/(name+'.stdout')).open('wb'); logs.append(log)
        proc = subprocess.Popen([str(x) for x in args], stdout=log, stderr=subprocess.STDOUT)
        procs.append(proc); return proc
    def player(name, boundary=None):
        args=[executable,'-batchmode','-logFile',work/(name+'.log'),'-kakapoRunDir',run,'-kakapoAudit']
        if boundary: args += ['-kakapoAuditPoint',boundary]
        return start(args,name)
    def read_marker(path, label):
        def read():
            try: return json.loads(path.read_text())
            except (FileNotFoundError,json.JSONDecodeError): return None
        return wait_for(read,30,label)
    try:
        start([sys.executable,'-B',ROOT/'service/run_deterministic_service.py','--rundir',run,'--profile-root',profile,
               '--world','alpha01','--revision',revision,'--line','b1','--script','gehen:0.4'], 'service')
        wait_for(lambda:(run/'service.json').is_file(),10,'service ready')
        p=player('player-first',point)
        boundary=read_marker(run/'audit-boundary.json',point)
        assert boundary['point']==point and boundary['running'], boundary
        p.kill(); assert p.wait(10)==-9, 'not a real SIGKILL'
        before=records(world_j); life=records(life_j)
        assert before[:len(life)]==life, 'prefix divergence before restart'
        accepts=[r for r in before if r['type']=='accept']; results=[r for r in before if r['type']=='result']
        assert len(accepts)==1, accepts
        initial=before[0]['pose']; physical=boundary['pose']; distance=sum((initial[a]-physical[a])**2 for a in ('x','y','z'))**.5
        if point=='before-motor': assert distance < .002 and before[-1]['type']=='accept' and not results
        if point=='during-motion': assert .02 < distance < .39 and before[-1]['type']=='progress' and not results
        if point=='after-effect': assert distance > .39 and not results
        if point=='after-commit': assert distance > .39 and len(results)==1 and before[-1]['type']=='result'
        assert boundary['seq']==before[-1]['seq'], 'boundary seq not durable seq'
        # Restart the exact same Player and journal. Open reservations must lock;
        # committed result must be reconciled, pose restored, and world stay paused.
        p2=player('player-restarted'); state=read_marker(run/'audit-state.json','restored state')
        time.sleep(1.0); assert p2.poll() is None, 'Player died during restore'
        assert records(world_j)==before, 'automatic movement or journal mutation on cold start'
        assert not state['running'], state
        if point!='after-commit':
            assert state['point']=='blocked', state
            assert not any(r['type']=='result' for r in records(life_j)), 'invented result'
            assert records(life_j)==before, 'unfinished prefix not reconciled'
        else:
            assert state['point']=='restored-paused' and state['seq']==before[-1]['seq'],state
            assert state['sim_ms']==before[-1]['sim_ms'],state
            for a in ('x','y','z'): assert abs(state['pose'][a]-before[-1]['pose'][a]) < .001,state
            assert records(life_j)==before, 'committed result not reconciled'
            # External explicit resume, not auto execution, through actual RequestResume.
            (run/'audit-resume').touch()
            wait_for(lambda:len([r for r in records(life_j) if r['type']=='result'])>1,20,'explicit resume result')
            life=records(life_j); world=records(world_j)
            assert world[:len(life)]==life and world[:len(before)]==before
            assert sum(r['type']=='result' and r['op']==results[0]['op'] for r in world)==1
        return {'point':point,'status':'PASS','kill_exit':-9,'distance_m':distance,
                'durable_records_at_kill':len(before),'restart_state':state}
    finally:
        for p in reversed(procs):
            if p.poll() is None:
                p.terminate()
                try:p.wait(5)
                except subprocess.TimeoutExpired:p.kill();p.wait(5)
        for log in logs:log.close()

def main():
    ap=argparse.ArgumentParser();ap.add_argument('--player',type=pathlib.Path,default=ROOT/'out/audit-player/Kakapo.app/Contents/MacOS/Kakapo'); ap.add_argument('--revision', choices=('r1','r2'), default='r2'); args=ap.parse_args()
    if not args.player.is_file():ap.error('Development Player not built')
    work=pathlib.Path(tempfile.mkdtemp(prefix='kakapo-player-crash-')); print('WORK',work,flush=True)
    report=[]
    try:
        for point in POINTS:
            try: row=scenario(args.player.resolve(),point,work/point,args.revision)
            except Exception as e: row={'point':point,'status':'FAIL','error':repr(e)}
            report.append(row); print(json.dumps(row),flush=True)
    finally:(work/'report.json').write_text(json.dumps(report,indent=2)+'\n')
    if not all(r['status']=='PASS' for r in report):sys.exit(1)

if __name__=='__main__':main()
