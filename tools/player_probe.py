#!/usr/bin/env python3
"""Isolated macOS Player + real Python smoke/soak; no user app or profile used.
All subprocesses belong to this probe. Reports JSON and preserves its test dir.
Use --seconds 1200 --reconnect to exercise sustained I/O and service SIGKILL.
"""
import argparse
import collections
import json
import pathlib
import re
import subprocess
import sys
import tempfile
import time

ROOT = pathlib.Path(__file__).resolve().parents[1]

def records(path):
    if not path.exists():
        return []
    raw = path.read_bytes()
    return [json.loads(line) for line in raw.split(b'\n')[:-1]]

def wait_for(predicate, timeout, label):
    end = time.monotonic() + timeout
    while time.monotonic() < end:
        value = predicate()
        if value:
            return value
        time.sleep(.1)
    raise RuntimeError('timeout: ' + label)

def rss(pid):
    result = subprocess.run(['ps', '-o', 'rss=', '-p', str(pid)], capture_output=True, text=True, check=True)
    return int(result.stdout.strip())

def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('--player', type=pathlib.Path, default=ROOT/'out/player/Kakapo.app/Contents/MacOS/Kakapo')
    ap.add_argument('--revision', choices=('r1','r2'), default='r2')
    ap.add_argument('--script', default='gehen:0.4,drehen:90')
    ap.add_argument('--reconnect-script', default=None, help='optional policy script after service restart')
    ap.add_argument('--repeat-from', type=int, default=None, help='test only: setup prefix once, repeat this script tail')
    ap.add_argument('--think-ms', type=int, default=0, help='delay synthetic decisions to a bounded stress rate')
    ap.add_argument('--min-interaction-cycles', type=int, default=0, help='r2 only: verify at least N pickup and placement results')
    ap.add_argument('--seconds', type=int, default=15)
    ap.add_argument('--reconnect', action='store_true')
    args = ap.parse_args()
    if args.seconds < 8: ap.error('minimum 8 seconds')
    if not 0 <= args.think_ms <= 1000: ap.error('think-ms must be 0..1000')
    if args.min_interaction_cycles < 0 or (args.min_interaction_cycles and args.revision != 'r2'): ap.error('interaction cycles require r2')
    if not args.player.is_file(): ap.error('player executable missing')
    work = pathlib.Path(tempfile.mkdtemp(prefix='kakapo-player-probe-'))
    run, profile = work/'run', work/'profile'
    world_j, life_j = run/'world_journal.jsonl', profile/'journal.jsonl'
    procs, logs = [], []
    def start(command, name):
        log = (work/(name+'.stdout')).open('wb'); logs.append(log)
        p = subprocess.Popen([str(x) for x in command], stdout=log, stderr=subprocess.STDOUT)
        procs.append(p); return p
    def service(name, script, repeat_from=None):
        (run/'service.json').unlink(missing_ok=True)
        p = start([sys.executable, '-B', ROOT/'service/run_deterministic_service.py', '--rundir', run,
                   '--profile-root', profile, '--world', 'alpha01', '--revision', args.revision, '--line', 'b1',
                   '--script', script, '--think-ms', args.think_ms, *(['--repeat-from', repeat_from] if repeat_from is not None else [])], name)
        wait_for(lambda: (run/'service.json').is_file(), 10, 'service ready')
        return p
    def check():
        # World is sole author; read service first to avoid racing a world append.
        life = records(life_j); world = records(world_j)
        assert world[:len(life)] == life, 'journal prefix mismatch'
        assert all(r['seq'] == i for i,r in enumerate(world)), 'sequence gap'
        return world, life
    def images():
        rows=[]
        for path in sorted(work.glob('service-*.stdout')):
            matches=re.findall(r'FRAME_OK count=(\d+) bytes=(\d+) last_sha256=([0-9a-f]{64}) size=(\d+x\d+)',path.read_text())
            if matches:
                count,size,digest,dimensions=matches[-1]
                rows.append({'service':path.stem,'verified_frames_at_least':int(count),'verified_bytes_at_least':int(size),
                             'last_sampled_sha256':digest,'dimensions':dimensions})
        return rows
    summary = {'work': str(work), 'samples': [], 'service_kill': None}
    print('WORK', work, flush=True)
    try:
        s = service('service-1', args.script, args.repeat_from)
        p = start([args.player.resolve(), '-batchmode', '-logFile', work/'player.log', '-kakapoRunDir', run], 'player')
        wait_for(lambda: any(r['type']=='result' for r in records(life_j)), 30, 'real Player result')
        start_time = time.monotonic(); next_sample = 0; restarted = False
        while time.monotonic()-start_time < args.seconds:
            elapsed = time.monotonic()-start_time
            if p.poll() is not None or s.poll() is not None: raise RuntimeError('unexpected process exit')
            if args.reconnect and not restarted and elapsed >= args.seconds/2:
                before = records(world_j)[-1]['seq']; t = time.monotonic(); s.kill(); s.wait(10)
                time.sleep(2); s = service('service-2', args.script if args.reconnect_script is None else args.reconnect_script,
                            args.repeat_from if args.reconnect_script is None else None)
                wait_for(lambda: bool(records(life_j)) and records(life_j)[-1]['seq'] > before+2, 60, 'reconnect progress')
                summary['service_kill'] = {'seq_before': before, 'reconnect_s': round(time.monotonic()-t, 2)}
                restarted = True
            if elapsed >= next_sample:
                world, life = check()
                sim_ms=world[-1]['sim_ms'] if world else 0
                if summary['samples']:
                    previous=summary['samples'][-1]
                    assert len(world)>previous['world_records'] and sim_ms>previous['sim_ms'], 'world stopped progressing during active soak (pause/fall/lock)'
                sample = {'seconds':round(elapsed,1),'world_records':len(world),'life_records':len(life),'sim_ms':sim_ms,
                          'player_rss_kib':rss(p.pid),'service_rss_kib':rss(s.pid),
                          'world_bytes':world_j.stat().st_size,'life_bytes':life_j.stat().st_size}
                summary['samples'].append(sample); print('SAMPLE',json.dumps(sample),flush=True)
                next_sample += min(60, max(2,args.seconds//5))
            time.sleep(.2)
        world, life = check(); counts=collections.Counter(r['type'] for r in world)
        assert counts['result'] >= 2 and counts['progress'] >= 1, 'no measured cycle'
        assert len(world)>summary['samples'][-1]['world_records'] and world[-1]['sim_ms']>summary['samples'][-1]['sim_ms'], 'world stopped before soak completion'
        if args.min_interaction_cycles:
            actions={}
            held=False
            interactions=collections.Counter()
            for r in world:
                if r['type']=='accept': actions[r['op']]=r['action']['kind']
                if r['type'] not in ('result','progress'): continue
                if r['type']=='result' and actions[r['op']]=='interagieren':
                    if r['status']=='applied':
                        assert r['sensed'].get('contact') is True, 'applied interaction without contact'
                        held=not held
                        interactions['pickup' if held else 'place']+=1
                    else: interactions[r['status']]+=1
                assert r['sensed']['load']==('present' if held else 'none'), 'invalid physical load transition'
            assert min(interactions['pickup'],interactions['place'])>=args.min_interaction_cycles, 'too few real interaction cycles'
            summary['interaction_counts']=dict(interactions)
        assert len(world)-len(life) < 10, 'service lag exceeds ten records'
        assert not args.reconnect or restarted, 'reconnect not exercised'
        image_proofs=images()
        assert len(image_proofs)==(2 if args.reconnect else 1), 'no actual verified PNG on every service connection'
        summary['image_proofs']=image_proofs
        summary.update({'status':'PASS','counts':dict(counts),'world_records':len(world),'life_records':len(life),
                        'seconds':round(time.monotonic()-start_time,1),'last_result':next(r for r in reversed(world) if r['type']=='result')})
    except BaseException as e:
        summary.update({'status':'FAIL','error':repr(e)})
        raise
    finally:
        for p in reversed(procs):
            if p.poll() is None:
                p.terminate()
                try: p.wait(5)
                except subprocess.TimeoutExpired: p.kill(); p.wait(5)
        for f in logs: f.close()
        (work/'report.json').write_text(json.dumps(summary,indent=2)+'\n')
        print(json.dumps(summary),flush=True)

if __name__ == '__main__': main()
