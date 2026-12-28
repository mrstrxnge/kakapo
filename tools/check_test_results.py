#!/usr/bin/env python3
"""Summarises a Unity Test Runner NUnit XML result file.

Mandatory-check semantics: a skipped, inconclusive, failed or missing test is never a pass.
Exit codes: 0 all mandatory checks passed, 1 check failed, 2 result file unreadable.
"""
import argparse
import sys
import xml.etree.ElementTree as ET


def main(argv):
    ap = argparse.ArgumentParser()
    ap.add_argument("path")
    ap.add_argument("--min-total", type=int, default=0,
                    help="minimum number of tests that must be present (missing mandatory checks fail)")
    args = ap.parse_args(argv[1:])
    try:
        root = ET.parse(args.path).getroot()
    except Exception as exc:  # noqa: BLE001
        print("RESULT FILE UNREADABLE:", args.path, exc)
        return 2

    def num(name):
        try:
            return int(root.attrib.get(name, "0") or 0)
        except ValueError:
            return -1

    total = num("total")
    passed = num("passed")
    failed = num("failed")
    inconclusive = num("inconclusive")
    skipped = num("skipped")
    result = root.attrib.get("result", "?")
    cases = list(root.iter("test-case"))
    bad = [tc for tc in cases if tc.attrib.get("result") != "Passed"]

    print("TESTS total=%d passed=%d failed=%d inconclusive=%d skipped=%d result=%s min_required=%d" % (
        total, passed, failed, inconclusive, skipped, result, args.min_total))
    for tc in bad[:20]:
        msg = ""
        failure = tc.find("failure")
        if failure is not None:
            node = failure.find("message")
            if node is not None and node.text:
                msg = node.text.strip().splitlines()[0]
        print("FAIL", tc.attrib.get("fullname"), "-", tc.attrib.get("result"), "|", msg)

    problems = []
    if total < 0 or passed < 0 or failed < 0 or inconclusive < 0 or skipped < 0:
        problems.append("malformed counters")
    if result != "Passed":
        problems.append("result=%s" % result)
    if failed:
        problems.append("failed=%d" % failed)
    if inconclusive:
        problems.append("inconclusive=%d" % inconclusive)
    if skipped:
        problems.append("skipped=%d (a skipped mandatory check is not a pass)" % skipped)
    if passed != total:
        problems.append("passed(%d)!=total(%d)" % (passed, total))
    if len(cases) < total:
        problems.append("only %d test-case entries for total %d (results missing)" % (len(cases), total))
    if total < args.min_total:
        problems.append("missing mandatory checks: total %d < required %d" % (total, args.min_total))
    if bad:
        problems.append("%d non-passed test cases" % len(bad))
    if problems:
        print("MANDATORY CHECK FAILED: " + "; ".join(problems))
        return 1
    print("MANDATORY CHECKS OK")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
