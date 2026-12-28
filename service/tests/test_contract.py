"""Contract tests against the shared fixtures in docs/contract/manifest.json."""

from __future__ import annotations

import json
import unittest
from pathlib import Path

from alpha_life.contract import (
    ContractError,
    ErrorCode,
    parse_message,
    try_parse_message,
)
from alpha_life.strict_json import parse_json

REPO = Path(__file__).resolve().parents[2]
CONTRACT_DIR = REPO / "docs" / "contract"
MANIFEST = json.loads((CONTRACT_DIR / "manifest.json").read_text(encoding="utf-8"))


def _read(rel: str) -> str:
    return (CONTRACT_DIR / rel).read_text(encoding="utf-8")


class FixtureTests(unittest.TestCase):
    def test_manifest_version(self):
        self.assertEqual(MANIFEST["version"], 1)
        self.assertGreaterEqual(len(MANIFEST["valid"]), 13)
        self.assertGreaterEqual(len(MANIFEST["invalid"]), 30)

    def test_valid_fixtures_parse_and_match_type(self):
        for entry in MANIFEST["valid"]:
            with self.subTest(file=entry["file"]):
                message = parse_message(_read(entry["file"]))
                self.assertEqual(message.type, entry["type"])
                if message.type == "replay":
                    self.assertIsNotNone(message.record)
                    self.assertIn(message.record.type, ("result", "progress", "tick"))
                    self.assertEqual(message.record.world, message.world)
                    self.assertEqual(message.record.revision, message.revision)
                    self.assertEqual(message.record.line, message.line)
                else:
                    self.assertIsNone(message.record)

    def test_valid_fixtures_round_trip_through_message_to_dict(self):
        from alpha_life.contract import message_to_dict

        for entry in MANIFEST["valid"]:
            with self.subTest(file=entry["file"]):
                message = parse_message(_read(entry["file"]))
                again = parse_message(json.dumps(message_to_dict(message)))
                self.assertEqual(message_to_dict(again), message_to_dict(message))

    def test_invalid_fixtures_reject_with_exact_error_code(self):
        for entry in MANIFEST["invalid"]:
            with self.subTest(file=entry["file"], expected=entry["error"]):
                text = _read(entry["file"])
                with self.assertRaises(ContractError) as ctx:
                    parse_message(text)
                self.assertEqual(ctx.exception.code, entry["error"])
                message, error = try_parse_message(text)
                self.assertIsNone(message)
                self.assertIsNotNone(error)
                self.assertEqual(error.code, entry["error"])

    def test_every_error_code_is_a_csharp_enum_name(self):
        for entry in MANIFEST["invalid"]:
            self.assertIn(entry["error"], ErrorCode.ALL)

    def test_specific_field_values_from_fixtures(self):
        result = parse_message(_read("examples/result.json"))
        self.assertEqual((result.seq, result.from_ms, result.sim_ms), (96, 18200, 18400))
        self.assertEqual(result.status, "applied")
        self.assertTrue(result.sensed.contact)
        self.assertEqual(result.sensed.load, "present")

        propose = parse_message(_read("examples/propose_schauen.json"))
        self.assertEqual(propose.action.kind, "schauen")
        self.assertAlmostEqual(propose.action.yaw_deg, -35.0)
        self.assertAlmostEqual(propose.action.pitch_deg, 12.5)

        observe = parse_message(_read("examples/observe.json"))
        self.assertEqual((observe.image.format, observe.image.width, observe.image.height),
                         ("png", 448, 336))

        replay = parse_message(_read("examples/replay.json"))
        self.assertEqual(replay.record.status, "applied")
        self.assertEqual(replay.record.session, "s7")  # original session is preserved
        self.assertEqual(replay.generation, 1)

        reconcile = parse_message(_read("examples/reconcile.json"))
        self.assertTrue(reconcile.has_op)
        reconcile_no_op = parse_message(_read("examples/reconcile_no_op.json"))
        self.assertFalse(reconcile_no_op.has_op)
        self.assertIsNone(reconcile_no_op.op)


class EdgeCaseTests(unittest.TestCase):
    def test_nonfinite_1e999_anywhere_is_nonfinite_number(self):
        text = _read("examples/observe.json").replace('"seq":95', '"seq":1e999')
        with self.assertRaises(ContractError) as ctx:
            parse_message(text)
        self.assertEqual(ctx.exception.code, ErrorCode.NonFiniteNumber)

        negative = _read("examples/observe.json").replace('"seq":95', '"seq":-1e999')
        with self.assertRaises(ContractError) as ctx:
            parse_message(negative)
        self.assertEqual(ctx.exception.code, ErrorCode.NonFiniteNumber)

    def test_duplicate_key_in_nested_object(self):
        text = _read("examples/observe.json").replace(
            '"width":448,"height":336', '"width":448,"width":336,"height":336'
        )
        with self.assertRaises(ContractError) as ctx:
            parse_message(text)
        self.assertEqual(ctx.exception.code, ErrorCode.DuplicateKey)

        nested_action = _read("examples/propose_schauen.json").replace(
            '"action":{"kind":"schauen"', '"action":{"kind":"schauen","kind":"schauen"'
        )
        with self.assertRaises(ContractError) as ctx:
            parse_message(nested_action)
        self.assertEqual(ctx.exception.code, ErrorCode.DuplicateKey)

        nested_sensed = _read("examples/result.json").replace(
            '"sensed":{"contact":true', '"sensed":{"contact":true,"contact":false'
        )
        with self.assertRaises(ContractError) as ctx:
            parse_message(nested_sensed)
        self.assertEqual(ctx.exception.code, ErrorCode.DuplicateKey)

    def test_non_object_root_and_trailing_content(self):
        for text in ('[]', '"tick"', '42', 'true', 'null'):
            with self.subTest(text=text):
                with self.assertRaises(ContractError) as ctx:
                    parse_message(text)
                self.assertEqual(ctx.exception.code, ErrorCode.MalformedJson)
        with self.assertRaises(ContractError) as ctx:
            parse_message(_read("examples/tick.json") + " x")
        self.assertEqual(ctx.exception.code, ErrorCode.MalformedJson)

    def test_depth_limit(self):
        self.assertIsInstance(parse_json("[" * 32 + "]" * 32), list)
        with self.assertRaises(ContractError) as ctx:
            parse_json("[" * 33 + "]" * 33)
        self.assertEqual(ctx.exception.code, ErrorCode.TooDeep)

    def test_string_length_and_input_size_limits(self):
        parse_json('"' + "a" * 4096 + '"')
        with self.assertRaises(ContractError) as ctx:
            parse_json('"' + "a" * 4097 + '"')
        self.assertEqual(ctx.exception.code, ErrorCode.TooLarge)
        with self.assertRaises(ContractError) as ctx:
            parse_json(" " * 65537)
        self.assertEqual(ctx.exception.code, ErrorCode.TooLarge)

    def test_integer_fields_reject_fraction_and_exponent(self):
        for bad in ("4.0", "1e3", "40e0"):
            text = _read("examples/tick.json").replace('"seq":97', f'"seq":{bad}')
            with self.subTest(bad=bad):
                with self.assertRaises(ContractError) as ctx:
                    parse_message(text)
                self.assertEqual(ctx.exception.code, ErrorCode.WrongType)

    def test_missing_nested_field_and_wrong_nested_type(self):
        missing = _read("examples/propose_schauen.json").replace(',"pitch_deg":12.5', "")
        with self.assertRaises(ContractError) as ctx:
            parse_message(missing)
        self.assertEqual(ctx.exception.code, ErrorCode.MissingField)

        wrong = _read("examples/propose_schauen.json").replace('"pitch_deg":12.5', '"pitch_deg":"12.5"')
        with self.assertRaises(ContractError) as ctx:
            parse_message(wrong)
        self.assertEqual(ctx.exception.code, ErrorCode.WrongType)

        wrong_action = _read("examples/propose_schauen.json").replace(
            '"action":{"kind":"schauen","yaw_deg":-35,"pitch_deg":12.5}', '"action":[]'
        )
        with self.assertRaises(ContractError) as ctx:
            parse_message(wrong_action)
        self.assertEqual(ctx.exception.code, ErrorCode.WrongType)

    def test_whitespace_and_key_order_do_not_matter(self):
        doc = json.loads(_read("examples/propose_gehen.json"))
        reordered = {key: doc[key] for key in reversed(list(doc))}
        text = json.dumps(reordered, indent=2)
        message = parse_message(text)
        self.assertEqual(message.type, "propose")
        self.assertEqual(message.action.kind, "gehen")
        self.assertAlmostEqual(message.action.distance_m, 0.8)

    def test_boundary_values_are_accepted(self):
        base = {
            "v": 1, "type": "propose", "session": "s7", "world": "w2", "revision": "r3",
            "generation": 4, "frame": "f19", "pose_seq": 81, "op": "o32", "line": "b1",
            "base_seq": 95,
        }
        for action in (
            {"kind": "schauen", "yaw_deg": 60, "pitch_deg": -30},
            {"kind": "drehen", "degrees": -180},
            {"kind": "gehen", "distance_m": 0.05},
            {"kind": "interagieren"},
        ):
            with self.subTest(action=action):
                doc = dict(base, action=action)
                self.assertEqual(parse_message(json.dumps(doc)).action.kind, action["kind"])
        # 32-character id is the upper bound.
        doc = dict(base, action={"kind": "interagieren"}, session="s" * 32)
        self.assertEqual(len(parse_message(json.dumps(doc)).session), 32)


class AcceptContractTests(unittest.TestCase):
    def test_accept_parses_and_serializes_in_canonical_wire_order(self):
        from alpha_life.contract import message_to_dict, to_wire

        text = _read("examples/accept.json").strip()
        message = parse_message(text)
        self.assertEqual((message.type, message.kind), ("accept", "accept"))
        self.assertTrue(message.is_world_event)
        self.assertEqual(
            (message.session, message.world, message.revision, message.line, message.generation),
            ("s7", "w2", "r3", "b1", 4),
        )
        self.assertEqual((message.seq, message.sim_ms, message.from_ms), (96, 18400, 18200))
        self.assertEqual((message.op, message.base_seq, message.frame, message.pose_seq),
                         ("o32", 95, "f19", 81))
        self.assertEqual(message.action.kind, "gehen")
        self.assertAlmostEqual(message.action.distance_m, 0.4)
        # Canonical wire order exactly as written by the C# side.
        self.assertEqual(to_wire(message), text)
        self.assertEqual(json.dumps(message_to_dict(message), separators=(",", ":")), text)
        again = parse_message(to_wire(message))
        self.assertEqual(message_to_dict(again), message_to_dict(message))

    def test_accept_requires_all_fields_and_no_extra_fields(self):
        doc = json.loads(_read("examples/accept.json"))
        for field in ("seq", "sim_ms", "from_ms", "op", "base_seq", "frame", "pose_seq", "action"):
            with self.subTest(missing=field):
                missing = dict(doc)
                del missing[field]
                with self.assertRaises(ContractError) as ctx:
                    parse_message(json.dumps(missing))
                self.assertEqual(ctx.exception.code, ErrorCode.MissingField)
        extra = dict(doc, extra=1)
        with self.assertRaises(ContractError) as ctx:
            parse_message(json.dumps(extra))
        self.assertEqual(ctx.exception.code, ErrorCode.UnknownField)

    def test_accept_validation_rules(self):
        doc = json.loads(_read("examples/accept.json"))

        def parse_with(**changes):
            return parse_message(json.dumps(dict(doc, **changes)))

        for changes in (
            {"from_ms": 18401},          # from_ms > sim_ms
            {"base_seq": 96},            # base_seq == seq
            {"base_seq": 97},            # base_seq > seq
            {"seq": -1},
            {"sim_ms": -1},
            {"from_ms": -1},
            {"base_seq": -1},
            {"pose_seq": -1},
            {"op": "bad op"},
            {"frame": "bad frame"},
            {"action": {"kind": "fliegen"}},
            {"action": {"kind": "schauen", "yaw_deg": 0, "pitch_deg": 0}},
        ):
            with self.subTest(changes=changes):
                with self.assertRaises(ContractError) as ctx:
                    parse_with(**changes)
                self.assertEqual(ctx.exception.code, ErrorCode.BadValue)

        with self.assertRaises(ContractError) as ctx:
            parse_with(seq=96.0)
        self.assertEqual(ctx.exception.code, ErrorCode.WrongType)
        with self.assertRaises(ContractError) as ctx:
            parse_with(action={"kind": "gehen", "distance_m": "0.4"})
        self.assertEqual(ctx.exception.code, ErrorCode.WrongType)

    def test_accept_is_allowed_as_embedded_replay_record(self):
        from alpha_life.contract import message_to_dict

        inner = json.loads(_read("examples/accept.json"))
        replay = {
            "v": 1, "type": "replay", "session": "s8", "world": inner["world"],
            "revision": inner["revision"], "line": inner["line"], "generation": 1,
            "record": inner,
        }
        message = parse_message(json.dumps(replay))
        self.assertEqual(message.type, "replay")
        self.assertEqual(message.record.type, "accept")
        self.assertEqual(message.record.op, "o32")
        self.assertEqual(parse_message(json.dumps(message_to_dict(message))).record.op, "o32")
        # binding must still match the outer replay message
        mismatch = dict(replay, world="w9")
        with self.assertRaises(ContractError) as ctx:
            parse_message(json.dumps(mismatch))
        self.assertEqual(ctx.exception.code, ErrorCode.BindingMismatch)
        # a non-world message is still not allowed as embedded record
        inner_observe = json.loads(_read("examples/observe.json"))
        bad = dict(replay, record=inner_observe)
        with self.assertRaises(ContractError) as ctx:
            parse_message(json.dumps(bad))
        self.assertEqual(ctx.exception.code, ErrorCode.BadValue)


if __name__ == "__main__":
    unittest.main()
