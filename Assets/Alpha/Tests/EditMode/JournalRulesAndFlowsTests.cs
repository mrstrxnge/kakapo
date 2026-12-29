using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using NUnit.Framework;
using Alpha.Contract;
using Alpha.Runtime;

namespace Alpha.Tests.EditMode
{
    /// <summary>
    /// STOP-review 29.12.2026 regressions: journal recovery (unterminated valid line, torn
    /// garbage tail, truncation before append, missing journal, second writer), shared operation
    /// invariants in Restore and the shared flow fixtures (docs/contract/flows).
    /// </summary>
    public class JournalRulesAndFlowsTests
    {
        private string _dir;

        [SetUp]
        public void SetUp()
        {
            _dir = Path.Combine(Path.GetTempPath(), "kakapo_jrf_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dir);
        }

        [TearDown]
        public void TearDown()
        {
            try { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); } catch (Exception) { }
        }

        private static string FlowDir =>
            Path.GetFullPath(Path.Combine(UnityEngine.Application.dataPath, "..", "docs", "contract", "flows"));

        private static string ToJson(JsonValue v)
        {
            var o = v as JsonObject;
            if (o != null)
            {
                var sb = new StringBuilder("{");
                for (int i = 0; i < o.Keys.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    JsonValue child;
                    o.TryGet(o.Keys[i], out child);
                    sb.Append(JsonOut.Str(o.Keys[i])).Append(':').Append(ToJson(child));
                }
                return sb.Append('}').ToString();
            }
            var a = v as JsonArray;
            if (a != null)
            {
                var sb = new StringBuilder("[");
                for (int i = 0; i < a.Items.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    sb.Append(ToJson(a.Items[i]));
                }
                return sb.Append(']').ToString();
            }
            if (v is JsonString) return JsonOut.Str(((JsonString)v).Value);
            if (v is JsonNumber) return ((JsonNumber)v).Raw;
            if (v is JsonBool) return ((JsonBool)v).Value ? "true" : "false";
            if (v is JsonNull) return "null";
            return "null";
        }

        private static GateConfig Cfg()
        {
            return new GateConfig { World = "w2", Revision = "r3", Line = "b1", ProfileKey = "p1", ChoiceBudgetMs = 8000 };
        }

        // ------------------------------------------------------------------ flows

        [Test]
        public void SharedFlows_EnforceTheSameOperationInvariants()
        {
            string[] files = Directory.GetFiles(FlowDir, "*.json");
            Assert.GreaterOrEqual(files.Length, 12, "shared flow fixtures missing");
            int checkedFlows = 0;
            foreach (string file in files)
            {
                JsonValue root;
                ContractError perr;
                Assert.IsTrue(StrictJson.TryParse(File.ReadAllText(file), out root, out perr), file + ": " + perr);
                var o = (JsonObject)root;
                JsonValue validVal;
                Assert.IsTrue(o.TryGet("valid", out validVal) && validVal is JsonBool, file + ": valid flag missing");
                bool expectedValid = ((JsonBool)validVal).Value;
                JsonValue recVal;
                Assert.IsTrue(o.TryGet("records", out recVal) && recVal is JsonArray, file + ": records missing");
                var records = new List<WorldMessage>();
                foreach (JsonValue item in ((JsonArray)recVal).Items)
                {
                    string itemJson = ToJson(item);
                    WorldMessage msg;
                    Assert.IsTrue(MessageParser.TryParse(itemJson, out msg, out perr), file + ": " + perr);
                    records.Add(msg);
                }

                // Identical redelivery of an already stored record (same seq, same canonical content)
                // is a no-op in the shared semantics; a differing record with an old seq is a conflict.
                var effective = new List<WorldMessage>();
                foreach (WorldMessage m in records)
                {
                    if (m.Seq <= effective.Count - 1)
                    {
                        if (m.Seq >= 0 && MessageWriter.ToJson(m) == MessageWriter.ToJson(effective[(int)m.Seq]))
                            continue;
                    }
                    effective.Add(m);
                }
                records = effective;

                WorldJournalState state;
                ContractError err;
                bool ok = WorldJournalRules.Validate(records, Cfg(), out state, out err);
                Assert.AreEqual(expectedValid, ok, Path.GetFileName(file) + ": validate -> " + (ok ? "valid" : err.ToString()));
                if (ok)
                {
                    var gate = new WorldGate(Cfg(), new VirtualClock());
                    Assert.IsTrue(gate.Restore(records, out err), Path.GetFileName(file) + ": restore -> " + err);
                    Assert.AreEqual(records.Count - 1, gate.LastSeq);
                }
                else
                {
                    var gate = new WorldGate(Cfg(), new VirtualClock());
                    Assert.IsFalse(gate.Restore(records, out _), Path.GetFileName(file) + ": invalid flow must not be restored");
                    Assert.AreEqual(-1, gate.LastSeq, "a rejected journal must not leave partially applied history");
                }
                checkedFlows++;
            }
            Assert.GreaterOrEqual(checkedFlows, 12);
        }

        // ------------------------------------------------------------------ restore invariants (STOP case 2)

        private static WorldMessage Tick(long seq, long simMs, long fromMs)
        {
            return new WorldMessage { Kind = MessageKind.Tick, Session = "s1", World = "w2", Revision = "r3", Line = "b1", Generation = 1, Seq = seq, SimMs = simMs, FromMs = fromMs };
        }

        private static WorldMessage Accept(long seq, string op, long baseSeq, long simMs, string frame = "f5", long poseSeq = 5)
        {
            return new WorldMessage
            {
                Kind = MessageKind.Accept, Session = "s1", World = "w2", Revision = "r3", Line = "b1", Generation = 1,
                Seq = seq, SimMs = simMs, FromMs = simMs, Op = op, BaseSeq = baseSeq, Frame = frame, PoseSeq = poseSeq,
                Action = new ActionSpec { Kind = "gehen", DistanceM = 0.4 },
            };
        }

        private static WorldMessage Result(long seq, string op, long baseSeq, long simMs, long fromMs, string frame = "f5", long poseSeq = 9)
        {
            return new WorldMessage
            {
                Kind = MessageKind.Result, Session = "s1", World = "w2", Revision = "r3", Line = "b1", Generation = 1,
                Seq = seq, SimMs = simMs, FromMs = fromMs, Op = op, BaseSeq = baseSeq, Frame = frame, PoseSeq = poseSeq,
                Status = "applied", Sensed = new Sensed { Contact = false, Load = "none" },
                Pose = new PoseFact { X = 0.0, Y = 0f, Z = -1.4, BodyYawDeg = 0, HeadYawDeg = 0, HeadPitchDeg = 0 },
            };
        }

        [Test]
        public void Restore_RejectsDuplicateResult_AndConcurrentAccepts()
        {
            var dupResult = new List<WorldMessage>
            {
                Tick(0, 0, 0), Tick(1, 100, 0), Accept(2, "o1", 1, 100),
                Result(3, "o1", 1, 200, 100),
                Result(4, "o1", 1, 300, 200),
            };
            var g1 = new WorldGate(Cfg(), new VirtualClock());
            ContractError err;
            Assert.IsFalse(g1.Restore(dupResult, out err), "duplicate result must be rejected");
            Assert.AreEqual(ErrorCode.ProtocolConflict, err.Code);
            Assert.AreEqual(-1, g1.LastSeq, "no partial history after a conflict");

            var twoAccepts = new List<WorldMessage>
            {
                Tick(0, 0, 0), Tick(1, 100, 0), Accept(2, "o1", 1, 100), Accept(3, "o2", 1, 100, "f6", 6),
            };
            var g2 = new WorldGate(Cfg(), new VirtualClock());
            Assert.IsFalse(g2.Restore(twoAccepts, out err), "second accept while one op is open must be rejected");
            Assert.AreEqual(ErrorCode.ProtocolConflict, err.Code);
            Assert.AreEqual(-1, g2.LastSeq);
        }

        [Test]
        public void Restore_RejectsProgressOrResultWithoutReservation()
        {
            var g = new WorldGate(Cfg(), new VirtualClock());
            ContractError err;
            Assert.IsFalse(g.Restore(new List<WorldMessage> { Tick(0, 0, 0), Tick(1, 100, 0), Result(2, "o1", 1, 100, 100) }, out err));
            Assert.AreEqual(ErrorCode.InvalidState, err.Code);
            Assert.AreEqual(-1, g.LastSeq);

            var progressNoAccept = new List<WorldMessage>
            {
                Tick(0, 0, 0), Tick(1, 100, 0),
                new WorldMessage { Kind = MessageKind.Progress, Session = "s1", World = "w2", Revision = "r3", Line = "b1", Generation = 1, Op = "o1", Frame = "f5", Seq = 2, SimMs = 100, FromMs = 100, PoseSeq = 6, Sensed = new Sensed() },
            };
            Assert.IsFalse(g.Restore(progressNoAccept, out err), "progress without reservation must be rejected");
            Assert.AreEqual(ErrorCode.InvalidState, err.Code);
        }

        [Test]
        public void Restore_ValidOp_WithPose_KeepsPhysicalFactsAndPendingResult()
        {
            var records = new List<WorldMessage>
            {
                Tick(0, 0, 0), Tick(1, 100, 0), Accept(2, "o1", 1, 100), Result(3, "o1", 1, 200, 100), Tick(4, 300, 200),
            };
            var g = new WorldGate(Cfg(), new VirtualClock());
            ContractError err;
            Assert.IsTrue(g.Restore(records, out err), err.ToString());
            Assert.AreEqual(4, g.LastSeq);
            Assert.IsTrue(g.HasPendingResult, "the last result stays pending until the service acknowledges it");
            Assert.IsNotNull(g.PendingResult.Pose, "physical facts must survive restart with the result");
            Assert.AreEqual(-1.4, g.PendingResult.Pose.Z, 1e-9);
            Assert.IsNull(g.OpenOp, "completed op must not be open");
        }

        [Test]
        public void Gate_ResultCarriesPose_PersistedInJournalAndValidated()
        {
            var f = new List<WorldMessage>();
            var clock = new VirtualClock();
            var rec = new RecordingSink();
            var gate = new WorldGate(new GateConfig { World = "w2", Revision = "r3", Line = "b1", ProfileKey = "p1", ChoiceBudgetMs = 8000, Sink = rec }, clock);
            ConnectOutcome outcome;
            Assert.IsTrue(gate.Connect(new HandshakeOffer { Version = 1, World = "w2", Revision = "r3", Line = "b1", ProfileKey = "p1", ServiceProcessedSeq = -1, ServiceSimMs = 0 }, out outcome), "connect");
            Assert.IsTrue(gate.ConfirmReconciled(out _));
            WorldMessage tick;
            ContractError err;
            Assert.IsTrue(gate.AppendTick(0, out tick, out err), err.ToString());
            WorldMessage observe;
            Assert.IsTrue(gate.OpenWindow(new CaptureSnapshot { Frame = "f5", PoseSeq = 5, Seq = 0, SimMs = 0 }, 8000, out observe, out err), err.ToString());
            var proposal = new WorldMessage { Kind = MessageKind.Propose, Session = observe.Session, World = "w2", Revision = "r3", Line = "b1", Generation = observe.Generation, Frame = "f5", PoseSeq = 5, Op = observe.Op, BaseSeq = 0, Action = new ActionSpec { Kind = "gehen", DistanceM = 0.4 } };
            Assert.AreEqual(ProposalDisposition.Accepted, gate.ReceivePropose(proposal, out err), err.ToString());
            WorldMessage result;
            var pose = new PoseFact { X = 0.1, Y = 0, Z = -1.41, BodyYawDeg = 90, HeadYawDeg = 3, HeadPitchDeg = -2 };
            Assert.IsTrue(gate.CompleteOperation("applied", new Sensed { Contact = false, Load = "none" }, 200, 9, pose, out result, out err), err.ToString());
            WorldMessage persisted = rec.Records[rec.Records.Count - 1];
            Assert.AreEqual(MessageKind.Result, persisted.Kind);
            Assert.IsNotNull(persisted.Pose, "pose must be stored with the result record");
            Assert.AreEqual(-1.41, persisted.Pose.Z, 1e-9);
            WorldMessage parsed;
            Assert.IsTrue(MessageParser.TryParse(MessageWriter.ToJson(result), out parsed, out err), err.ToString());
            Assert.IsNotNull(parsed.Pose);
            Assert.AreEqual(90, parsed.Pose.BodyYawDeg, 1e-9);
        }

        // ------------------------------------------------------------------ file journal recovery (STOP case 1)

        private sealed class RecordingSink : IWorldJournalSink
        {
            public readonly List<WorldMessage> Records = new List<WorldMessage>();
            public bool TryAppend(WorldMessage record, out string error)
            {
                error = null;
                Records.Add(record.Clone());
                return true;
            }
        }

        private List<WorldMessage> MakeRecords(out string journalPath)
        {
            var clock = new VirtualClock();
            var sink = new RecordingSink();
            var gate = new WorldGate(new GateConfig { World = "w2", Revision = "r3", Line = "b1", ProfileKey = "p1", Sink = sink }, clock);
            ConnectOutcome outcome;
            Assert.IsTrue(gate.Connect(new HandshakeOffer { Version = 1, World = "w2", Revision = "r3", Line = "b1", ProfileKey = "p1", ServiceProcessedSeq = -1, ServiceSimMs = 0 }, out outcome), "connect");
            Assert.IsTrue(gate.ConfirmReconciled(out _));
            WorldMessage t;
            ContractError err;
            Assert.IsTrue(gate.AppendTick(0, out t, out err), err.ToString());
            Assert.IsTrue(gate.AppendTick(100, out t, out err), err.ToString());
            journalPath = Path.Combine(_dir, FileWorldJournal.FileName);
            FileWorldJournal journal;
            string oerr;
            Assert.IsTrue(FileWorldJournal.Open(journalPath, true, out journal, out oerr), oerr);
            foreach (WorldMessage r in sink.Records) Assert.IsTrue(journal.TryAppend(r, out oerr), oerr);
            journal.Close();
            return sink.Records;
        }

        [Test]
        public void FileJournal_UnterminatedValidLine_IsNotACommittedRecord_AndIsTruncatedOnOpen()
        {
            var records = MakeRecords(out string path);
            string committed = File.ReadAllText(path);
            // a syntactically complete record WITHOUT trailing newline is an uncommitted append
            string validUnterminated = MessageWriter.ToJson(Tick(2, 200, 100));
            File.WriteAllText(path, committed + validUnterminated);

            List<WorldMessage> loaded;
            string err;
            Assert.IsTrue(FileWorldJournal.TryLoad(path, out loaded, out err), err);
            Assert.AreEqual(2, loaded.Count, "an unterminated line must never be read as a record");

            FileWorldJournal journal;
            Assert.IsTrue(FileWorldJournal.Open(path, false, out journal, out err), err);
            try
            {
                Assert.AreEqual(validUnterminated.Length, journal.TornBytesDiscarded, "the unterminated tail must be removed");
                Assert.IsTrue(journal.TryAppend(Tick(2, 200, 100), out err), err);
            }
            finally
            {
                journal.Close();
            }
            Assert.IsTrue(FileWorldJournal.TryLoad(path, out loaded, out err), "reload after append must be clean: " + err);
            Assert.AreEqual(3, loaded.Count);
            Assert.AreEqual(MessageKind.Tick, loaded[2].Kind);
            Assert.AreEqual(2, loaded[2].Seq);
        }

        [Test]
        public void FileJournal_TornGarbageTail_IsRepairedBeforeAppend_AndReloadsClean()
        {
            MakeRecords(out string path);
            File.AppendAllText(path, "{\"v\":1,\"type\":\"tick\",\"seq\":2,\"sim_");

            FileWorldJournal journal;
            string err;
            Assert.IsTrue(FileWorldJournal.Open(path, false, out journal, out err), err);
            try
            {
                Assert.Greater(journal.TornBytesDiscarded, 0, "torn bytes must be discarded on open");
                Assert.IsTrue(journal.TryAppend(Tick(2, 200, 100), out err), err);
            }
            finally
            {
                journal.Close();
            }
            List<WorldMessage> loaded;
            Assert.IsTrue(FileWorldJournal.TryLoad(path, out loaded, out err), "reload after repair+append must work: " + err);
            Assert.AreEqual(3, loaded.Count, "no torn bytes may remain in the journal");
        }

        [Test]
        public void FileJournal_MissingFile_IsNotSilentlyCreated_AndSecondWriterIsRejected()
        {
            string missing = Path.Combine(_dir, "does_not_exist.jsonl");
            FileWorldJournal journal;
            string err;
            Assert.IsFalse(FileWorldJournal.Open(missing, false, out journal, out err), "missing journal must not be created silently");
            Assert.IsFalse(File.Exists(missing));

            MakeRecords(out string path);
            FileWorldJournal first;
            Assert.IsTrue(FileWorldJournal.Open(path, false, out first, out err), err);
            try
            {
                FileWorldJournal second;
                string err2;
                Assert.IsFalse(FileWorldJournal.Open(path, false, out second, out err2), "a second writer must be rejected while the first holds the journal");
                Assert.IsNotNull(err2);
            }
            finally
            {
                first.Close();
            }
        }

        [Test]
        public void FileJournal_BlankCommittedLine_IsCorruption()
        {
            MakeRecords(out string path);
            File.AppendAllText(path, "\n");
            string before = File.ReadAllText(path);
            Assert.IsFalse(FileWorldJournal.Open(path, false, out var j, out var error));
            Assert.IsFalse(FileWorldJournal.TryLoad(path, out var loaded, out error));
            Assert.AreEqual(before, File.ReadAllText(path));
        }

        [Test]
        public void FileJournal_ReplacedPath_PoisonsWriterAndDoesNotAppend()
        {
            MakeRecords(out string path);
            byte[] original=File.ReadAllBytes(path);
            Assert.IsTrue(FileWorldJournal.Open(path, false, out var journal, out var error), error);
            try
            {
                string moved=path+".moved";
                File.Move(path,moved);
                File.WriteAllBytes(path,original);
                long size=new FileInfo(moved).Length;
                Assert.IsFalse(journal.TryAppend(Tick(2,200,100),out error));
                Assert.IsTrue(journal.Poisoned);
                Assert.AreEqual(size,new FileInfo(moved).Length);
                Assert.AreEqual(size,new FileInfo(path).Length);
            }
            finally { journal.Close(); }
        }

        [Test]
        public void FileJournal_CorruptCommittedLine_FailsOpenWithoutModification()
        {
            MakeRecords(out string path);
            string[] lines = File.ReadAllText(path).Split('\n');
            lines[0] = "{not json}";
            string corrupt = string.Join("\n", lines);
            File.WriteAllText(path, corrupt);

            FileWorldJournal journal;
            string err;
            Assert.IsFalse(FileWorldJournal.Open(path, false, out journal, out err), "a complete invalid line is corruption, not a silent reset");
            Assert.IsNotNull(err);
            Assert.AreEqual(corrupt, File.ReadAllText(path), "corrupt file must not be modified");
        }
    }
}
