#!/usr/bin/env python3
"""Opt-in resident policy. Existing Unity wire, local vision only; no script."""
import argparse
import signal
import threading
from alpha_learning.policy import LearningService
from alpha_learning.provider import LocalVisionProvider


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--rundir", required=True)
    parser.add_argument("--profile-root", required=True)
    parser.add_argument("--world", default="alpha01")
    parser.add_argument("--revision", default="r2")
    parser.add_argument("--line", default="b1")
    parser.add_argument("--endpoint", required=True, help="http://127.0.0.1:PORT/v1/chat/completions")
    parser.add_argument("--model", required=True)
    parser.add_argument("--max-tokens", type=int, default=384)
    parser.add_argument("--request-timeout", type=float, default=5.8)
    parser.add_argument("--min-call-seconds", type=float, default=1.5)
    parser.add_argument("--idle-sim-ms", type=int, default=10000)
    parser.add_argument("--max-calls-minute", type=int, default=12)
    parser.add_argument("--reflection-after", type=int, default=6)
    parser.add_argument("--duration", type=float, default=0)
    args = parser.parse_args()
    provider = LocalVisionProvider(args.endpoint,args.model,args.max_tokens)
    service = LearningService(args.profile_root,args.world,args.revision,args.line,provider,
                              request_timeout=args.request_timeout,min_call_seconds=args.min_call_seconds,
                              idle_sim_ms=args.idle_sim_ms,max_calls_minute=args.max_calls_minute,
                              reflection_after=args.reflection_after)
    stop = threading.Event()
    def halt(*_):
        stop.set()
    signal.signal(signal.SIGINT,halt)
    signal.signal(signal.SIGTERM,halt)
    timer = None
    if args.duration > 0:
        timer = threading.Timer(args.duration,stop.set);timer.daemon=True;timer.start()
    try:
        service.serve(args.rundir,stop,lambda port:print("LEARNING_SERVICE_READY",port,flush=True))
    finally:
        if timer:
            timer.cancel()
    print("LEARNING_SERVICE_STOPPED",flush=True)


if __name__ == "__main__":
    main()
