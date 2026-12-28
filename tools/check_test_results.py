#!/usr/bin/env python3
"""Summarises a Unity Test Runner NUnit XML result file and exits non-zero on failure."""
import sys
import xml.etree.ElementTree as ET


def main(path):
    try:
        tree = ET.parse(path)
    except Exception as exc:  # noqa: BLE001
        print("RESULT FILE UNREADABLE:", path, exc)
        return 2
    root = tree.getroot()
    total = root.attrib.get("total", "?")
    passed = root.attrib.get("passed", "?")
    failed = int(root.attrib.get("failed", "0") or 0)
    inconclusive = int(root.attrib.get("inconclusive", "0") or 0)
    skipped = int(root.attrib.get("skipped", "0") or 0)
    result = root.attrib.get("result", "?")
    print("TESTS total=%s passed=%s failed=%d inconclusive=%d skipped=%d result=%s" % (
        total, passed, failed, inconclusive, skipped, result))
    problems = []
    for tc in root.iter("test-case"):
        if tc.attrib.get("result") not in ("Passed", "Skipped"):
            problems.append(tc)
    for tc in problems[:20]:
        msg = ""
        failure = tc.find("failure")
        if failure is not None:
            msg_node = failure.find("message")
            if msg_node is not None and msg_node.text:
                msg = msg_node.text.strip().splitlines()[0]
        print("FAIL", tc.attrib.get("fullname"), "-", tc.attrib.get("result"), "|", msg)
    return 0 if failed == 0 and inconclusive == 0 and result in ("Passed", "Failed") and failed == 0 and len(problems) == 0 else 1


if __name__ == "__main__":
    sys.exit(main(sys.argv[1]))
