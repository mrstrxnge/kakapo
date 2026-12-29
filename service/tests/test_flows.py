"""Shared flow tests: replay docs/contract/flows/*.json through LifeJournal."""

from __future__ import annotations

import json
import tempfile
import unittest
from pathlib import Path

from alpha_life.contract import is_valid_id
from alpha_life.journal import JournalError, LifeJournal

REPO = Path(__file__).resolve().parents[2]
FLOW_DIR = REPO / "docs" / "contract" / "flows"


class SharedFlowTests(unittest.TestCase):
    def test_all_shared_flows(self):
        paths = sorted(FLOW_DIR.glob("*.json"))
        self.assertGreaterEqual(len(paths), 12)
        for path in paths:
            flow = json.loads(path.read_text(encoding="utf-8"))
            with self.subTest(flow=flow["name"]):
                self.assertEqual(flow["name"], path.stem)
                self.assertIsInstance(flow["valid"], bool)
                records = flow["records"]
                self.assertIsInstance(records, list)
                for record in records:
                    self.assertEqual(
                        (record["world"], record["revision"], record["line"]),
                        ("w2", "r3", "b1"),
                    )
                with tempfile.TemporaryDirectory() as tmp:
                    journal = LifeJournal.create(Path(tmp) / "profile")
                    try:
                        self.assertTrue(is_valid_id(journal.profile_key))
                        if flow["valid"]:
                            for record in records:
                                outcome = journal.apply_world_event(json.dumps(record))
                                self.assertIn(outcome, ("applied", "duplicate"))
                            self.assertFalse(journal.locked)
                        else:
                            raised = False
                            for record in records:
                                try:
                                    journal.apply_world_event(json.dumps(record))
                                except JournalError:
                                    raised = True
                                    break
                            self.assertTrue(
                                raised,
                                "expected the invalid flow to raise JournalError",
                            )
                            self.assertTrue(journal.locked)
                    finally:
                        journal.close()


if __name__ == "__main__":
    unittest.main()
