#!/usr/bin/env python3
"""CLI: deterministic Alpha test service (loopback contract peer for the Unity WorldLink).

Usage:
  python3 service/run_deterministic_service.py --rundir DIR --profile-root DIR
      --world w1 --revision r1 --line b1 --script "gehen:0.4,drehen:90" [--think-ms 0]
      [--drop-acks 0] [--duration SECONDS --exit-on-stop]
Writes DIR/service.json {"port","token","pid"} and serves until killed (SIGINT/SIGTERM close
the journal cleanly; a kill -9 leaves the journal recoverable by design).
"""
import argparse
import os
import signal
import sys
import threading

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from alpha_life.deterministic import DeterministicService, parse_script  # noqa: E402


class TailTestService(DeterministicService):
    """Test policy only: execute a setup prefix once, repeat a named tail.

    Does not add a resident behavior, model capability or transport field.
    """
    def __init__(self, *args, repeat_from, **kwargs):
        super().__init__(*args, **kwargs)
        if type(repeat_from) is not int or not 0 <= repeat_from < len(self.script):
            self.journal.close()
            raise ValueError("invalid test script repeat boundary")
        self.repeat_from = repeat_from

    def _propose_for(self, observe, png):
        if self._script_index >= len(self.script):
            self._script_index = self.repeat_from
        return super()._propose_for(observe, png)


def main(argv=None):
    ap = argparse.ArgumentParser()
    ap.add_argument("--rundir", required=True)
    ap.add_argument("--profile-root", required=True)
    ap.add_argument("--world", required=True)
    ap.add_argument("--revision", required=True)
    ap.add_argument("--line", required=True)
    ap.add_argument("--script", default="")
    ap.add_argument("--repeat-from", type=int, default=None,
                   help="test-only: execute setup prefix once, repeat from this zero-based script index")
    ap.add_argument("--think-ms", type=int, default=0)
    ap.add_argument("--drop-acks", type=int, default=0)
    ap.add_argument("--duration", type=float, default=0.0, help="0 = until killed")
    args = ap.parse_args(argv)

    service_type = TailTestService if args.repeat_from is not None else DeterministicService
    options = {"repeat_from": args.repeat_from} if args.repeat_from is not None else {}
    service = service_type(
        args.profile_root, args.world, args.revision, args.line,
        parse_script(args.script), think_ms=args.think_ms, drop_acks=args.drop_acks,
        **options,
    )
    stop = threading.Event()

    def _stop(_signum, _frame):
        stop.set()

    signal.signal(signal.SIGINT, _stop)
    signal.signal(signal.SIGTERM, _stop)

    def _ready(port):
        print("SERVICE_READY port=%d token_len=%d profile_key=%s" % (port, len(service.token), service.journal.profile_key), flush=True)

    if args.duration > 0:
        threading.Timer(args.duration, stop.set).start()
    service.serve(args.rundir, stop_event=stop, ready_callback=_ready)
    print("SERVICE_STOPPED", flush=True)
    return 0


if __name__ == "__main__":
    sys.exit(main())
