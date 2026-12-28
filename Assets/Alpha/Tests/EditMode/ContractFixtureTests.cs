using System.Collections.Generic;
using System.IO;
using NUnit.Framework;
using Alpha.Contract;

namespace Alpha.Tests.EditMode
{
    public class ContractFixtureTests
    {
        private static string FixtureDir =>
            Path.GetFullPath(Path.Combine(UnityEngine.Application.dataPath, "..", "docs", "contract"));

        private static JsonObject LoadManifest()
        {
            string text = File.ReadAllText(Path.Combine(FixtureDir, "manifest.json"));
            JsonValue root;
            ContractError err;
            Assert.IsTrue(StrictJson.TryParse(text, out root, out err), "manifest parse: " + err);
            return (JsonObject)root;
        }

        private static bool TryGetString(JsonObject o, string key, out string value)
        {
            JsonValue v;
            value = null;
            if (!o.TryGet(key, out v)) return false;
            var s = v as JsonString;
            if (s == null) return false;
            value = s.Value;
            return true;
        }

        [Test]
        public void Manifest_HasFixtures()
        {
            var manifest = LoadManifest();
            JsonValue v;
            Assert.IsTrue(manifest.TryGet("valid", out v) && v is JsonArray);
            Assert.GreaterOrEqual(((JsonArray)v).Items.Count, 10);
            Assert.IsTrue(manifest.TryGet("invalid", out v) && v is JsonArray);
            Assert.GreaterOrEqual(((JsonArray)v).Items.Count, 25);
        }

        [Test]
        public void ValidFixtures_Parse_WithExpectedType_AndRoundTripCanonically()
        {
            var manifest = LoadManifest();
            JsonValue v;
            manifest.TryGet("valid", out v);
            var valid = (JsonArray)v;
            int count = 0;
            foreach (var item in valid.Items)
            {
                var o = (JsonObject)item;
                string file = null, type = null;
                Assert.IsTrue(TryGetString(o, "file", out file));
                Assert.IsTrue(TryGetString(o, "type", out type));
                string text = File.ReadAllText(Path.Combine(FixtureDir, file));

                WorldMessage msg;
                ContractError err;
                Assert.IsTrue(MessageParser.TryParse(text, out msg, out err), file + ": " + err);
                Assert.AreEqual(type, msg.Type, file);

                string first = MessageWriter.ToJson(msg);
                WorldMessage msg2;
                ContractError err2;
                Assert.IsTrue(MessageParser.TryParse(first, out msg2, out err2), file + " round trip: " + err2);
                string second = MessageWriter.ToJson(msg2);
                Assert.AreEqual(first, second, file + " canonical writer is stable");
                count++;
            }
            Assert.AreEqual(valid.Items.Count, count);
        }

        [Test]
        public void InvalidFixtures_AreRejected_WithExpectedCode()
        {
            var manifest = LoadManifest();
            JsonValue v;
            manifest.TryGet("invalid", out v);
            var invalid = (JsonArray)v;
            int count = 0;
            foreach (var item in invalid.Items)
            {
                var o = (JsonObject)item;
                string file = null, expected = null;
                Assert.IsTrue(TryGetString(o, "file", out file));
                Assert.IsTrue(TryGetString(o, "error", out expected));
                string text = File.ReadAllText(Path.Combine(FixtureDir, file));

                WorldMessage msg;
                ContractError err;
                bool ok = MessageParser.TryParse(text, out msg, out err);
                Assert.IsFalse(ok, file + " should be rejected but parsed as " + (msg != null ? msg.Type : "?"));
                Assert.AreEqual(expected, err.Code.ToString(), file + ": " + err.Detail);
                count++;
            }
            Assert.AreEqual(invalid.Items.Count, count);
        }

        [Test]
        public void HandoffExample_FieldsAreBound()
        {
            string text = File.ReadAllText(Path.Combine(FixtureDir, "examples", "observe.json"));
            WorldMessage msg;
            ContractError err;
            Assert.IsTrue(MessageParser.TryParse(text, out msg, out err), err.ToString());
            Assert.AreEqual(MessageKind.Observe, msg.Kind);
            Assert.AreEqual("s7", msg.Session);
            Assert.AreEqual("w2", msg.World);
            Assert.AreEqual("r3", msg.Revision);
            Assert.AreEqual("b1", msg.Line);
            Assert.AreEqual(4, msg.Generation);
            Assert.AreEqual(95, msg.Seq);
            Assert.AreEqual("f19", msg.Frame);
            Assert.AreEqual(81, msg.PoseSeq);
            Assert.AreEqual("o32", msg.Op);
            Assert.AreEqual(18200, msg.SimMs);
            Assert.AreEqual(8000, msg.RemainingMs);
            Assert.AreEqual("png", msg.Image.Format);
            Assert.AreEqual(448, msg.Image.Width);
            Assert.AreEqual(336, msg.Image.Height);
        }

        [Test]
        public void ReplayFixture_EmbedsWorldEvent_WithOwnOriginBinding()
        {
            string text = File.ReadAllText(Path.Combine(FixtureDir, "examples", "replay.json"));
            WorldMessage msg;
            ContractError err;
            Assert.IsTrue(MessageParser.TryParse(text, out msg, out err), err.ToString());
            Assert.AreEqual(MessageKind.Replay, msg.Kind);
            Assert.AreEqual("s8", msg.Session);
            Assert.AreEqual(1, msg.Generation);
            Assert.IsNotNull(msg.Record);
            Assert.AreEqual(MessageKind.Result, msg.Record.Kind);
            Assert.AreEqual("s7", msg.Record.Session);
            Assert.AreEqual(4, msg.Record.Generation);
            Assert.AreEqual(96, msg.Record.Seq);
            Assert.AreEqual(18200, msg.Record.FromMs);
            Assert.AreEqual(18400, msg.Record.SimMs);
            Assert.IsTrue(msg.Record.IsWorldEvent);
        }

        [Test]
        public void StrictJson_RejectsNonCanonicalNumbers_AndAcceptsEscapes()
        {
            JsonValue v;
            ContractError err;
            Assert.IsFalse(StrictJson.TryParse("{\"a\":01}", out v, out err));
            Assert.AreEqual(ErrorCode.MalformedJson, err.Code);
            Assert.IsFalse(StrictJson.TryParse("{\"a\":1e999}", out v, out err));
            Assert.AreEqual(ErrorCode.NonFiniteNumber, err.Code);
            Assert.IsTrue(StrictJson.TryParse("{\"a\":\"\\u0041\\n\"}", out v, out err), err.ToString());
            var obj = (JsonObject)v;
            JsonValue inner;
            Assert.IsTrue(obj.TryGet("a", out inner));
            Assert.AreEqual("A\n", ((JsonString)inner).Value);
        }
    }
}
