using System;
using System.Collections.Generic;
using System.IO;
using NUnit.Framework;
using Alpha.Contract;
using Alpha.Runtime;

namespace Alpha.Tests.EditMode
{
    /// <summary>
    /// World journal persistence + gate commit point (work order: "Persistenz absichern",
    /// "Unity und Python vollständig verbinden" part 1): accept reservation committed before the
    /// motor, result committed before anything is sent, crash restore, storage failure handling.
    /// </summary>
    public class WorldJournalGateTests
    {
        private sealed class RecordingSink : IWorldJournalSink
        {
            public readonly List<WorldMessage> Records = new List<WorldMessage>();
            public bool Fail;
            public string FailMessage = "injected disk error";

            public bool TryAppend(WorldMessage record, out string error)
            {
                error = null;
                if (Fail) { error = FailMessage; return false; }
                Records.Add(record.Clone());
                return true;
            }
        }

        private sealed class Fx
        {
            public readonly VirtualClock Clock = new VirtualClock();
            public readonly RecordingSink Sink = new RecordingSink();
            public WorldGate Gate;

            public Fx(RecordingSink sink = null)
            {
                var cfg = new GateConfig
                {
                    World = "alpha01",
                    Revision = "r1",
                    Line = "b1",
                    ProfileKey = "p1",
                    ChoiceBudgetMs = 8000,
                    Sink = sink ?? Sink,
                };
                Gate = new WorldGate(cfg, Clock);
            }

            public static HandshakeOffer Offer(long processed = -1, long sim = 0, string openOp = null, bool paused = false)
            {
                return new HandshakeOffer
                {
                    Version = 1, World = "alpha01", Revision = "r1", Line = "b1", ProfileKey = "p1",
                    ServiceProcessedSeq = processed, ServiceSimMs = sim, ServiceOpenOp = openOp, ServicePaused = paused,
                };
            }

            public void ConnectReady()
            {
                ConnectOutcome outcome;
                Assert.IsTrue(Gate.Connect(Offer(), out outcome), outcome.Error.HasValue ? outcome.Error.Value.ToString() : "connect");
                Assert.IsTrue(outcome.Accepted);
                ContractError err;
                Assert.IsTrue(Gate.ConfirmReconciled(out err), err.ToString());
            }

            public WorldMessage Tick(long simMs)
            {
                WorldMessage t;
                ContractError err;
                Assert.IsTrue(Gate.AppendTick(simMs, out t, out err), err.ToString());
                return t;
            }

            public WorldMessage Open(string frame, long poseSeq)
            {
                WorldMessage observe;
                ContractError err;
                var snap = new CaptureSnapshot { Frame = frame, PoseSeq = poseSeq, Seq = Gate.LastSeq, SimMs = Gate.LastSimMs };
                Assert.IsTrue(Gate.OpenWindow(snap, 8000, out observe, out err), err.ToString());
                return observe;
            }

            public static WorldMessage Propose(WorldMessage observe, ActionSpec action)
            {
                return new WorldMessage
                {
                    Kind = MessageKind.Propose,
                    Session = observe.Session,
                    World = observe.World,
                    Revision = observe.Revision,
                    Line = observe.Line,
                    Generation = observe.Generation,
                    Frame = observe.Frame,
                    PoseSeq = observe.PoseSeq,
                    Op = observe.Op,
                    Action = action,
                    BaseSeq = observe.Seq,
                };
            }

            public void Accept(WorldMessage observe, ActionSpec action)
            {
                ContractError err;
                Assert.AreEqual(ProposalDisposition.Accepted, Gate.ReceivePropose(Propose(observe, action), out err), err.ToString());
            }
        }

        private static ActionSpec Go(double m) => new ActionSpec { Kind = "gehen", DistanceM = m };

        private string _dir;

        [SetUp]
        public void SetUp()
        {
            _dir = Path.Combine(Path.GetTempPath(), "kakapo_wj_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dir);
        }

        [TearDown]
        public void TearDown()
        {
            try { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); } catch (Exception) { }
        }

        [Test]
        public void Gate_PersistsAcceptReservation_BeforeExecution_AndResultAfter()
        {
            var f = new Fx();
            f.ConnectReady();
            f.Tick(0);                 // seq 0
            var obs = f.Open("f1", 1);
            f.Accept(obs, Go(0.4));    // seq 1: accept reservation

            Assert.AreEqual(1, f.Gate.LastSeq);
            Assert.AreEqual(2, f.Sink.Records.Count, "start tick + accept must be committed before the motor");
            WorldMessage accept = f.Sink.Records[1];
            Assert.AreEqual(MessageKind.Accept, accept.Kind);
            Assert.AreEqual(1, accept.Seq);
            Assert.AreEqual(f.Gate.OpenOp, accept.Op);
            Assert.AreEqual(obs.Seq, accept.BaseSeq);
            Assert.AreEqual("f1", accept.Frame);
            Assert.AreEqual(1, accept.PoseSeq);
            Assert.AreEqual("gehen", accept.Action.Kind);
            Assert.AreEqual(0.4, accept.Action.DistanceM, 1e-9);
            Assert.AreEqual(State(f.Gate), GateState.Executing);

            WorldMessage progress;
            ContractError err;
            Assert.IsTrue(f.Gate.AppendProgress(new CaptureSnapshot { Frame = "f1", PoseSeq = 2, Seq = 0, SimMs = 0 }, new Sensed(), 20, out progress, out err), err.ToString());
            Assert.AreEqual(2, progress.Seq);
            WorldMessage result;
            Assert.IsTrue(f.Gate.CompleteOperation("applied", new Sensed { Contact = false, Load = "none" }, 200, 11, out result, out err), err.ToString());
            Assert.AreEqual(3, result.Seq);
            Assert.AreEqual(4, f.Sink.Records.Count);
            Assert.AreEqual(MessageKind.Result, f.Sink.Records[3].Kind);
            Assert.AreEqual(3, f.Sink.Records[3].Seq);
            Assert.AreEqual(11, f.Sink.Records[3].PoseSeq);
        }

        [Test]
        public void Gate_StorageFailure_OnAccept_RejectsAndStartsNothing()
        {
            var f = new Fx();
            f.ConnectReady();
            f.Tick(0);
            var obs = f.Open("f1", 1);
            f.Sink.Fail = true;
            ContractError err;
            Assert.AreEqual(ProposalDisposition.Rejected, f.Gate.ReceivePropose(Fx.Propose(obs, Go(0.4)), out err));
            Assert.AreEqual(ErrorCode.StorageFailed, err.Code);
            Assert.IsTrue(f.Gate.IsLocked);
            Assert.AreEqual(ErrorCode.StorageFailed, f.Gate.LockCode);
            Assert.AreEqual(0, f.Gate.LastSeq, "no journal record may exist without a durable write");
            Assert.AreEqual(1, f.Sink.Records.Count);
            Assert.IsFalse(f.Gate.Journal[0].Kind == MessageKind.Accept);
            WorldMessage p;
            Assert.IsFalse(f.Gate.AppendProgress(new CaptureSnapshot { Frame = "f1", PoseSeq = 2, Seq = 0, SimMs = 0 }, new Sensed(), 20, out p, out err));
        }

        [Test]
        public void Gate_StorageFailure_OnComplete_ReturnsNoSuccess_ThenRetryCompletes()
        {
            var f = new Fx();
            f.ConnectReady();
            f.Tick(0);
            var obs = f.Open("f1", 1);
            f.Accept(obs, Go(0.4));
            long before = f.Gate.LastSeq;

            f.Sink.Fail = true;
            WorldMessage progress;
            ContractError err;
            Assert.IsFalse(f.Gate.AppendProgress(new CaptureSnapshot { Frame = "f1", PoseSeq = 2, Seq = 0, SimMs = 0 }, new Sensed(), 20, out progress, out err));
            Assert.AreEqual(ErrorCode.StorageFailed, err.Code);
            Assert.IsTrue(f.Gate.IsLocked);
            Assert.AreEqual(before, f.Gate.LastSeq, "failed write must not create a record");

            WorldMessage result;
            Assert.IsFalse(f.Gate.CompleteOperation("applied", new Sensed(), 200, 11, out result, out err));
            Assert.AreEqual(ErrorCode.StorageFailed, err.Code);
            Assert.IsNull(result, "a failed durable write must not produce a success result");
            Assert.IsFalse(f.Gate.HasPendingResult, "nothing may be pending for sending after a failed write");
            Assert.AreEqual(2, f.Sink.Records.Count, "sink received nothing while failing");

            f.Sink.Fail = false;
            Assert.IsTrue(f.Gate.CompleteOperation("applied", new Sensed(), 200, 11, out result, out err), err.ToString());
            Assert.IsTrue(f.Gate.HasPendingResult);
            Assert.AreEqual(GateState.AwaitingAck, f.Gate.State, "the successful retry clears the storage lock");
            Assert.IsFalse(f.Gate.IsLocked);
            Assert.AreEqual(MessageKind.Result, f.Sink.Records[f.Sink.Records.Count - 1].Kind);
        }

        [Test]
        public void Gate_Restore_ReopensUnfinishedOp_ConfirmRefused_UntilFinalized_ThenAcked()
        {
            var f = new Fx();
            f.ConnectReady();
            f.Tick(0);
            f.Tick(100);               // seq 1
            var obs = f.Open("f1", 3);
            f.Accept(obs, Go(0.4));    // seq 2: accepted, then "crash" (no result)
            string op = obs.Op;
            var records = f.Gate.Journal;

            // restart: fresh gate restored from the durable records
            var g2 = new WorldGate(new GateConfig { World = "alpha01", Revision = "r1", Line = "b1", ProfileKey = "p1", ChoiceBudgetMs = 8000 }, new VirtualClock());
            ContractError err;
            Assert.IsTrue(g2.Restore(records, out err), err.ToString());
            Assert.AreEqual(2, g2.LastSeq);
            Assert.AreEqual(100, g2.LastSimMs);
            Assert.AreEqual(GateState.Disconnected, g2.State);
            Assert.AreEqual(op, g2.OpenOp, "the accepted op must still be open after restart");

            // the service saw tick 0 only and reports the open op
            ConnectOutcome outcome;
            Assert.IsTrue(g2.Connect(Fx.Offer(processed: 0, sim: 0, openOp: op), out outcome), outcome.Error.HasValue ? outcome.Error.Value.ToString() : "connect");
            Assert.IsTrue(outcome.Accepted);
            Assert.AreEqual(2, outcome.Replays.Count, "accept record must be replayed to the service");

            // the old operation is never executed again: confirm is refused until it is finalized
            Assert.IsFalse(g2.ConfirmReconciled(out err));
            Assert.AreEqual(ErrorCode.InvalidState, err.Code);

            WorldMessage result;
            Assert.IsTrue(g2.CompleteOperation("aborted", new Sensed(), 100, 3, out result, out err), err.ToString());
            Assert.AreEqual(3, result.Seq);
            Assert.AreEqual(op, result.Op);
            Assert.AreEqual(GateState.Reconciling, g2.State);
            Assert.IsTrue(g2.ConfirmReconciled(out err), err.ToString());
            Assert.AreEqual(GateState.AwaitingAck, g2.State);

            var ack = new WorldMessage
            {
                Kind = MessageKind.Ack, Session = g2.Session, World = "alpha01", Revision = "r1", Line = "b1",
                Generation = g2.Generation, Op = result.Op, Seq = result.Seq,
            };
            Assert.IsTrue(g2.ReceiveAck(ack, out err), err.ToString());
            Assert.AreEqual(GateState.Ready, g2.State);
        }

        [Test]
        public void Gate_Restore_PendingResultIsReplayed_AndAckClosesIt()
        {
            var f = new Fx();
            f.ConnectReady();
            f.Tick(0);
            var obs = f.Open("f1", 1);
            f.Accept(obs, Go(0.4));
            WorldMessage result;
            ContractError err;
            Assert.IsTrue(f.Gate.CompleteOperation("applied", new Sensed(), 40, 4, out result, out err), err.ToString());
            // crash after durable result, before the ack arrived
            var records = f.Gate.Journal;

            var g2 = new WorldGate(new GateConfig { World = "alpha01", Revision = "r1", Line = "b1", ProfileKey = "p1", ChoiceBudgetMs = 8000 }, new VirtualClock());
            Assert.IsTrue(g2.Restore(records, out err), err.ToString());
            Assert.IsTrue(g2.HasPendingResult);

            // the service already stored everything (lost ack): the open result is repeated for comparison
            ConnectOutcome outcome;
            Assert.IsTrue(g2.Connect(Fx.Offer(processed: result.Seq, sim: 40), out outcome), outcome.Error.HasValue ? outcome.Error.Value.ToString() : "connect");
            Assert.AreEqual(1, outcome.Replays.Count);
            Assert.AreEqual(MessageKind.Result, outcome.Replays[0].Record.Kind);
            Assert.AreEqual(result.Seq, outcome.Replays[0].Record.Seq);
            Assert.IsTrue(g2.ConfirmReconciled(out err), err.ToString());
            Assert.AreEqual(GateState.AwaitingAck, g2.State);

            var ack = new WorldMessage
            {
                Kind = MessageKind.Ack, Session = g2.Session, World = "alpha01", Revision = "r1", Line = "b1",
                Generation = g2.Generation, Op = result.Op, Seq = result.Seq,
            };
            Assert.IsTrue(g2.ReceiveAck(ack, out err), err.ToString());
            Assert.AreEqual(GateState.Ready, g2.State);
        }

        [Test]
        public void Gate_Restore_RejectsCorruptJournals()
        {
            var f = new Fx();
            f.ConnectReady();
            f.Tick(0);  // seq 0
            f.Tick(100);
            var good = f.Gate.Journal;

            Func<List<WorldMessage>, ContractError> restore = list =>
            {
                var g = new WorldGate(new GateConfig { World = "alpha01", Revision = "r1", Line = "b1", ProfileKey = "p1" }, new VirtualClock());
                ContractError err;
                Assert.IsFalse(g.Restore(list, out err), "corrupt journal must be rejected");
                return err;
            };

            var gap = new List<WorldMessage> { good[0], good[1] };
            gap[1] = gap[1].Clone();
            gap[1].Seq = 5;
            Assert.AreEqual(ErrorCode.BadValue, restore(gap).Code, "seq gap");

            Assert.AreEqual(ErrorCode.BadValue, restore(new List<WorldMessage> { good[1] }).Code, "must start with start tick at 0");

            var foreign = new List<WorldMessage> { good[0].Clone(), good[1].Clone() };
            foreign[1].Line = "b9";
            Assert.AreEqual(ErrorCode.BindingMismatch, restore(foreign).Code, "foreign binding");

            var timeJump = new List<WorldMessage> { good[0].Clone(), good[1].Clone() };
            timeJump[1].FromMs = 0; // should be 0 -> ok; make it wrong
            timeJump[1].FromMs = 40;
            Assert.AreEqual(ErrorCode.BadValue, restore(timeJump).Code, "time must chain");
        }

        [Test]
        public void FileJournal_AppendLoad_TornTailDiscarded_CorruptLineFails()
        {
            var f = new Fx();
            f.ConnectReady();
            f.Tick(0);
            f.Tick(100);
            var obs = f.Open("f1", 3);
            f.Accept(obs, Go(0.4));

            string path = Path.Combine(_dir, FileWorldJournal.FileName);
            var journal = new FileWorldJournal(path);
            journal.Open();
            foreach (var rec in f.Gate.Journal) Assert.IsTrue(journal.TryAppend(rec, out _), "append " + rec.Seq);
            journal.Close();
            string full = File.ReadAllText(path);
            Assert.AreEqual(3, full.Split('\n').Length - 1, "one committed line per record");

            // torn final write: crash in the middle of an append leaves a partial line without newline
            File.WriteAllText(path, full + "{\"v\":1,\"type\":\"tick\",\"seq\":3,\"sim_");
            List<WorldMessage> loaded;
            string error;
            Assert.IsTrue(FileWorldJournal.TryLoad(path, out loaded, out error), error);
            Assert.AreEqual(3, loaded.Count, "torn tail must be discarded");
            Assert.AreEqual(MessageKind.Accept, loaded[2].Kind);

            // a complete (newline-terminated) corrupt line in the middle must fail the load
            string[] lines = full.Split('\n');
            lines[1] = "{not json}";
            File.WriteAllText(path, string.Join("\n", lines));
            Assert.IsFalse(FileWorldJournal.TryLoad(path, out loaded, out error), "corrupt committed line must fail the load");
            Assert.IsNotEmpty(error);
        }

        private static GateState State(WorldGate gate) => gate.State;
    }
}
