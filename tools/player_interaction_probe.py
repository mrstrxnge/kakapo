#!/usr/bin/env python3
"""Actual r2 Development Player: SIGKILL before and after cube commit.
The deterministic script is a test policy, NOT the resident's knowledge/goal.
Each run has a new profile and real Metal POV frames; no synthetic effect.
"""
import argparse
import json
import math
import pathlib
import subprocess
import sys
import tempfile
import time
from player_probe import ROOT, records, wait_for

SCRIPT = 'gehen:2,gehen:0.95,schauen:0:-30,schauen:0:-15,interagieren,drehen:180,gehen:0.4,interagieren'

def scenario(executable, point, occurrence, work):
    work.mkdir()
    run, profile = work/'run', work/'profile'
    world, life = run/'world_journal.jsonl', profile/'journal.jsonl'
    procs, logs = [], []
    def start(args, name):
        f = (work/(name+'.stdout')).open('wb')
        logs.append(f)
        p = subprocess.Popen(list(map(str, args)), stdout=f, stderr=subprocess.STDOUT)
        procs.append(p)
        return p
    def player(name, boundary=None):
        args=[executable,'-batchmode','-logFile',work/(name+'.log'),'-kakapoRunDir',run,'-kakapoAudit']
        if boundary:
            args += ['-kakapoAuditPoint',boundary,'-kakapoAuditInteractionOccurrence',occurrence]
        return start(args,name)
    def marker(name):
        def read():
            try: return json.loads((run/name).read_text())
            except (FileNotFoundError,json.JSONDecodeError): return None
        return wait_for(read,40,name)
    def interactions(rows):
        actions={r['op']:r['action']['kind'] for r in rows if r['type']=='accept'}
        return [r for r in rows if r['type']=='result' and actions[r['op']]=='interagieren']
    try:
        start([sys.executable,'-B',ROOT/'service/run_deterministic_service.py','--rundir',run,
               '--profile-root',profile,'--world','alpha01','--revision','r2','--line','b1',
               '--script',SCRIPT], 'service')
        wait_for(lambda:(run/'service.json').is_file(),10,'service ready')
        p=player('first',point)
        boundary=marker('audit-boundary.json')
        assert boundary['point']==point and boundary['running']
        # A physical effect precedes its journal commit, verified from actual transform.
        held = occurrence == 1
        assert boundary['cube']['held'] == held
        assert boundary['cube']['collider'] != held
        if not held:
            pose=boundary['pose']; yaw=math.radians(pose['yaw'])
            assert abs(boundary['cube']['x']-(pose['x']+math.sin(yaw)*.7)) < .002
            assert abs(boundary['cube']['z']-(pose['z']+math.cos(yaw)*.7)) < .002
            assert abs(boundary['cube']['y']-.06) < .001
        p.kill(); assert p.wait(10)==-9
        before=records(world); confirmed=interactions(before)
        confirmed_life=records(life)
        assert before[:len(confirmed_life)]==confirmed_life
        assert len(confirmed)==occurrence-(point=='after-effect')
        for index,result in enumerate(confirmed):
            assert result['status']=='applied'
            assert result['sensed']['contact'] is True
            assert result['sensed']['load']==('present' if index==0 else 'none')
        assert boundary['seq']==before[-1]['seq']
        if occurrence==2:
            assert any(r['type']=='progress' and r['seq']>confirmed[0]['seq'] and
                       r['sensed']['load']=='present' for r in before), 'no carried progress facts'
        p2=player('restored')
        state=marker('audit-state.json')
        time.sleep(1)
        assert p2.poll() is None and not state['running']
        assert records(world)==before and records(life)==before
        if point=='after-effect':
            assert state['point']=='blocked'
            assert len(interactions(records(world)))==len(confirmed)
        else:
            assert state['point']=='restored-paused'
            assert state['seq']==before[-1]['seq']
            assert state['cube']['held']==held and state['cube']['collider']!=held
            for axis in ('x','y','z'):
                assert abs(state['cube'][axis]-boundary['cube'][axis])<.001, (state,boundary)
            (run/'audit-resume').touch()
            wait_for(lambda: any(r['type']=='result' and r['seq']>before[-1]['seq'] for r in records(life)),
                     20, 'explicit resume result')
            now_life, now_world = records(life), records(world)
            assert now_world[:len(now_life)]==now_life and now_world[:len(before)]==before
            for result in confirmed:
                assert sum(r['type']=='result' and r['op']==result['op'] for r in now_world)==1
        assert 'FRAME_OK' in (work/'service.stdout').read_text()
        return {'status':'PASS','point':point,'occurrence':occurrence,'kill_exit':-9,
                'confirmed_interactions':len(confirmed),'boundary':boundary,'restart':state}
    finally:
        for p in reversed(procs):
            if p.poll() is None:
                p.terminate()
                try:p.wait(5)
                except subprocess.TimeoutExpired:p.kill();p.wait(5)
        for log in logs:log.close()

def main():
    ap=argparse.ArgumentParser()
    ap.add_argument('--player',type=pathlib.Path,default=ROOT/'out/audit-player/Kakapo.app/Contents/MacOS/Kakapo')
    args=ap.parse_args()
    if not args.player.is_file():ap.error('Development Player not built')
    work=pathlib.Path(tempfile.mkdtemp(prefix='kakapo-interaction-probe-'))
    print('WORK',work,flush=True)
    report=[]
    for occurrence in (1,2):
        for point in ('after-effect','after-commit'):
            try: row=scenario(args.player.resolve(),point,occurrence,work/f'{point}-{occurrence}')
            except Exception as e: row={'status':'FAIL','point':point,'occurrence':occurrence,'error':repr(e)}
            report.append(row); print(json.dumps(row),flush=True)
    (work/'report.json').write_text(json.dumps(report,indent=2)+'\n')
    if not all(r['status']=='PASS' for r in report):sys.exit(1)
if __name__=='__main__':main()
