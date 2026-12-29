#!/usr/bin/env python3
"""Use an explicitly provided existing llama.cpp binary/model/projector, no downloads.
Starts a temporary literal-loopback server, runs the actual vision Player probe,
and terminates only those processes. The resident is not given a test script.
"""
import argparse
import http.client
import json
import pathlib
import socket
import signal
import subprocess
import sys
import tempfile
import time
from player_probe import ROOT,wait_for


def main():
    p=argparse.ArgumentParser(description=__doc__)
    p.add_argument("--llama-server",type=pathlib.Path,required=True)
    p.add_argument("--model-file",type=pathlib.Path,required=True)
    p.add_argument("--mmproj",type=pathlib.Path,required=True)
    p.add_argument("--player",type=pathlib.Path,required=True)
    p.add_argument("--seconds",type=int,default=150)
    args=p.parse_args()
    for path in (args.llama_server,args.model_file,args.mmproj,args.player):
        if not path.is_file():p.error("missing explicit local file: "+str(path))
    work=pathlib.Path(tempfile.mkdtemp(prefix="kakapo-local-model-"))
    with socket.socket() as sock:
        sock.bind(("127.0.0.1",0));port=sock.getsockname()[1]
    command=[args.llama_server.resolve(),"--model",args.model_file.resolve(),"--mmproj",args.mmproj.resolve(),
             "--alias","kakapo-local-vision","--host","127.0.0.1","--port",port,
             "--ctx-size","8192","--parallel","1","--gpu-layers","99","--reasoning","off"]
    print("LOCAL_MODEL_WORK",work,flush=True)
    procs=[]
    with (work/"llama.stdout").open("wb") as log:
        proc=subprocess.Popen(list(map(str,command)),stdout=log,stderr=subprocess.STDOUT);procs.append(proc)
        def ready():
            if proc.poll() is not None:raise RuntimeError("local model exited")
            conn=http.client.HTTPConnection("127.0.0.1",port,timeout=.5)
            try:
                conn.request("GET","/health")
                return conn.getresponse().status==200
            except OSError:return False
            finally:conn.close()
        try:
            t=time.monotonic();wait_for(ready,60,"local vision model ready")
            print("MODEL_READY_SECONDS",round(time.monotonic()-t,2),flush=True)
            result=subprocess.Popen([sys.executable,"-B",str(ROOT/"tools/player_learning_probe.py"),
                "--player",str(args.player.resolve()),"--endpoint",f"http://127.0.0.1:{port}/v1/chat/completions",
                "--model","kakapo-local-vision","--seconds",str(args.seconds)])
            procs.append(result)
            deadline=time.monotonic()+args.seconds+60
            while result.poll() is None and time.monotonic()<deadline:
                if proc.poll() is not None:
                    result.send_signal(signal.SIGINT)
                    try:result.wait(10)
                    except subprocess.TimeoutExpired:pass
                    raise RuntimeError(f"local model server exited {proc.returncode}; inspect isolated model log")
                time.sleep(.25)
            if result.poll() != 0:
                raise RuntimeError("real vision probe failed or exceeded its test deadline; inspect output")
        finally:
            for process in reversed(procs):
                if process.poll() is None:
                    process.terminate()
                    try:process.wait(5)
                    except subprocess.TimeoutExpired:process.kill();process.wait(5)


if __name__=="__main__":main()
