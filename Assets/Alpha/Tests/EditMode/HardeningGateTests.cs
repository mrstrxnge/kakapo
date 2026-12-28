using System.Collections.Generic;
using NUnit.Framework;
using Alpha.Contract;

namespace Alpha.Tests.EditMode
{
    /// <summary>
    /// Regression tests from the independent foundation review (P0-1, P0-2, P0-5, P0-6 + start-tick invariant).
    /// </summary>
    public class HardeningGateTests
    {
        private sealed class Fx
        {
            public readonly VirtualClock Clock = new VirtualClock();
            public readonly GateConfig Config;
            public readonly WorldGate Gate;
            private int _sessions;
            private int _ops;

            public Fx()
            {
                Config = new GateConfig { World = "w2", Revision = "r3", Line = "b1", ProfileKey = "p1" };
                Config.SessionIdFactory = () => "s" + (++_sessions);
                Config.OpIdFactory = () => "o" + (++_ops);
                Gate = new WorldGate(Config, Clock);
            }

            public HandshakeOffer Offer(long processed = -1, long sim = 0, string openOp = null, bool paused = false)
            {
                return new HandshakeOffer
                {
                    Version = 1,
                    World = Config.World,
                    Revision = Config.Revision,
                    Line = Config.Line,
                    ProfileKey = Config.ProfileKey,
                    ServiceProcessedSeq = processed,
                    ServiceSimMs = sim,
                    ServiceOpenOp = openOp,
                    ServicePaused = paused,
                };
            }

            public ConnectOutcome Connect(long processed = -1, long sim = 0, string openOp = null, bool paused = false)
            {
                ConnectOutcome outcome;
                bool ok = Gate.Connect(Offer(processed, sim, openOp, paused), out outcome);
                Assert.IsTrue(ok, outcome.Error.HasValue ? outcome.Error.Value.ToString() : "connect failed");
                return outcome;
            }

            public void ReconcileDone()
            {
                ContractError err;
                Assert.IsTrue(Gate.ConfirmReconciled(out err), err.ToString());
            }

            public void ConnectReady(long processed = -1, long sim = 0, string openOp = null, bool paused = false)
            {
                Connect(processed, sim, openOp, paused);
                ReconcileDone();
            }

            public WorldMessage Tick(long sim)
            {
                WorldMessage t;
                ContractError err;
                Assert.IsTrue(Gate.AppendTick(sim, out t, out err), err.ToString());
                return t;
            }

            public WorldMessage Open(long seq, long sim, string frame = "f1", long pose = 1, long remaining = 8000)
            {
                WorldMessage obs;
                ContractError err;
                Assert.IsTrue(Gate.OpenWindow(new CaptureSnapshot { Frame = frame, PoseSeq = pose, Seq = seq, SimMs = sim }, remaining, out obs, out err), err.ToString());
                return obs;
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
                    BaseSeq = observe.Seq,
                    Action = action,
                };
            }

            public WorldMessage Ack(WorldMessage result)
            {
                return new WorldMessage
                {
                    Kind = MessageKind.Ack,
                    Session = Gate.Session,
                    World = Config.World,
                    Revision = Config.Revision,
                    Line = Config.Line,
                    Generation = Gate.Generation,
                    Op = result.Op,
                    Seq = result.Seq,
                };
            }
        }

        private static ActionSpec Interact() => new ActionSpec { Kind = "interagieren" };
        private static ActionSpec Go(double m) => new ActionSpec { Kind = "gehen", DistanceM = m };
        private static Sensed None() => new Sensed { Contact = false, Load = "none" };

        private static WorldMessage Wire(WorldMessage m)
        {
            string json = MessageWriter.ToJson(m);
            WorldMessage parsed;
            ContractError err;
            Assert.IsTrue(MessageParser.TryParse(json, out parsed, out err), "wire round trip failed: " + err + " json=" + json);
            return parsed;
        }

        private static void AssertAccepted(Fx f, WorldMessage observe, ActionSpec action)
        {
            ContractError err;
            var d = f.Gate.ReceivePropose(Wire(Fx.Propose(observe, action)), out err);
            Assert.AreEqual(ProposalDisposition.Accepted, d, err.ToString());
        }

        private static WorldMessage Reconcile(Fx f, long afterSeq)
        {
            return new WorldMessage
            {
                Kind = MessageKind.Reconcile,
                Session = f.Gate.Session,
                World = f.Config.World,
                Revision = f.Config.Revision,
                Line = f.Config.Line,
                Generation = f.Gate.Generation,
                AfterSeq = afterSeq,
            };
        }

        [Test]
        public void P0_1_ReconcileConflict_LocksGate_AndBlocksAllNewEffects()
        {
            var f = new Fx();
            f.ConnectReady();
            f.Tick(0);

            List<WorldMessage> replays;
            ContractError err;
            Assert.IsFalse(f.Gate.HandleReconcile(Reconcile(f, 500), out replays, out err));
            Assert.AreEqual(ErrorCode.ReconcileConflict, err.Code);
            Assert.IsTrue(f.Gate.IsLocked);
            Assert.AreEqual(ErrorCode.ReconcileConflict, f.Gate.LockCode);

            // No new window, no time, no proposal while locked.
            WorldMessage obs;
            Assert.IsFalse(f.Gate.OpenWindow(new CaptureSnapshot { Frame = "f1", PoseSeq = 1, Seq = 0, SimMs = 0 }, 8000, out obs, out err));
            Assert.AreEqual(ErrorCode.ReconcileConflict, err.Code);
            WorldMessage tick;
            Assert.IsFalse(f.Gate.AppendTick(100, out tick, out err));
            Assert.AreEqual(ErrorCode.ReconcileConflict, err.Code);
            var p = new WorldMessage
            {
                Kind = MessageKind.Propose, Session = f.Gate.Session, World = f.Config.World, Revision = f.Config.Revision,
                Line = f.Config.Line, Generation = f.Gate.Generation, Frame = "f1", PoseSeq = 1, Op = "o99", BaseSeq = 0, Action = Interact(),
            };
            Assert.AreEqual(ProposalDisposition.Rejected, f.Gate.ReceivePropose(p, out err));
            Assert.AreEqual(ErrorCode.ReconcileConflict, err.Code);
            Assert.AreEqual(0, f.Gate.LastSeq);

            // A fresh handshake with consistent facts recovers.
            Assert.IsTrue(f.Gate.Disconnect(out err), err.ToString());
            f.Connect(processed: 0, sim: 0);
            f.ReconcileDone();
            Assert.AreEqual(GateState.Ready, f.Gate.State);
            Assert.IsFalse(f.Gate.IsLocked);
            f.Open(0, 0);
        }

        [Test]
        public void P0_1_ProtocolConflict_BlocksEffects_ButAllowsFinalizeAckAndFreshHandshake()
        {
            var f = new Fx();
            f.ConnectReady();
            f.Tick(0);
            var obs = f.Open(0, 0);
            AssertAccepted(f, obs, Go(1.0));

            ContractError err;
            Assert.AreEqual(ProposalDisposition.Rejected, f.Gate.ReceivePropose(Fx.Propose(obs, Go(0.5)), out err));
            Assert.AreEqual(ErrorCode.ProtocolConflict, err.Code);
            Assert.IsTrue(f.Gate.IsLocked);
            Assert.AreEqual(GateState.Locked, f.Gate.State);

            WorldMessage msg;
            Assert.IsFalse(f.Gate.AppendTick(100, out msg, out err));
            Assert.AreEqual(ErrorCode.ProtocolConflict, err.Code);
            WorldMessage obs2;
            Assert.IsFalse(f.Gate.OpenWindow(new CaptureSnapshot { Frame = "f2", PoseSeq = 2, Seq = 0, SimMs = 0 }, 8000, out obs2, out err));
            Assert.AreEqual(ErrorCode.ProtocolConflict, err.Code);
            Assert.IsFalse(f.Gate.AppendProgress(new CaptureSnapshot { Frame = "f1", PoseSeq = 2, Seq = 0, SimMs = 0 }, None(), 20, out msg, out err));
            Assert.AreEqual(ErrorCode.ProtocolConflict, err.Code);

            // Finalizing the already accepted operation and closing its delivery are the only allowed steps.
            WorldMessage result;
            Assert.IsTrue(f.Gate.CompleteOperation("aborted", None(), 100, 2, out result, out err), err.ToString());
            Assert.AreEqual(GateState.Locked, f.Gate.State);
            Assert.IsTrue(f.Gate.ReceiveAck(Wire(f.Ack(result)), out err), err.ToString());
            Assert.AreEqual(GateState.Locked, f.Gate.State);

            // Still locked: no new effects without a fresh handshake.
            Assert.IsFalse(f.Gate.AppendTick(120, out msg, out err));
            Assert.AreEqual(ErrorCode.ProtocolConflict, err.Code);

            Assert.IsTrue(f.Gate.Disconnect(out err), err.ToString());
            f.Connect(processed: result.Seq, sim: result.SimMs);
            f.ReconcileDone();
            Assert.AreEqual(GateState.Ready, f.Gate.State);
            Assert.IsFalse(f.Gate.IsLocked);
            f.Tick(120);
        }

        [Test]
        public void P0_2_PauseResumeConfirm_WithUnfinishedOperation_FailsUntilFinalized()
        {
            var f = new Fx();
            f.ConnectReady();
            f.Tick(0);
            var obs = f.Open(0, 0);
            AssertAccepted(f, obs, Go(2.0));

            ContractError err;
            Assert.IsTrue(f.Gate.Pause(out err), err.ToString());
            Assert.IsTrue(f.Gate.Resume(out err), err.ToString());
            Assert.AreEqual(GateState.Reconciling, f.Gate.State);

            // Must not silently return to Executing.
            Assert.IsFalse(f.Gate.ConfirmReconciled(out err));
            Assert.AreEqual(ErrorCode.InvalidState, err.Code);
            Assert.AreEqual(GateState.Reconciling, f.Gate.State);

            WorldMessage result;
            Assert.IsTrue(f.Gate.CompleteOperation("aborted", None(), 100, 2, out result, out err), err.ToString());
            Assert.AreEqual(1, result.Generation);
            Assert.AreEqual("aborted", result.Status);

            f.ReconcileDone();
            Assert.AreEqual(GateState.AwaitingAck, f.Gate.State);
            Assert.IsTrue(f.Gate.ReceiveAck(Wire(f.Ack(result)), out err), err.ToString());
            Assert.AreEqual(GateState.Ready, f.Gate.State);
        }

        [Test]
        public void P0_2_DisconnectReconnectConfirm_WithUnfinishedOperation_FailsUntilFinalized()
        {
            var f = new Fx();
            f.ConnectReady();
            f.Tick(0);
            var obs = f.Open(0, 0);
            AssertAccepted(f, obs, Go(2.0));

            ContractError err;
            Assert.IsTrue(f.Gate.Disconnect(out err), err.ToString());
            f.Connect(processed: 0, sim: 0, openOp: obs.Op);
            Assert.AreEqual(GateState.Reconciling, f.Gate.State);
            Assert.IsFalse(f.Gate.ConfirmReconciled(out err));
            Assert.AreEqual(ErrorCode.InvalidState, err.Code);

            WorldMessage result;
            Assert.IsTrue(f.Gate.CompleteOperation("aborted", None(), 0, 2, out result, out err), err.ToString());
            f.ReconcileDone();
            Assert.AreEqual(GateState.AwaitingAck, f.Gate.State);
            Assert.IsTrue(f.Gate.ReceiveAck(Wire(f.Ack(result)), out err), err.ToString());
            Assert.AreEqual(GateState.Ready, f.Gate.State);
        }

        [Test]
        public void P0_2_HandshakeServicePaused_LeadsToPausedAfterConfirm()
        {
            var f = new Fx();
            ConnectOutcome outcome;
            Assert.IsTrue(f.Gate.Connect(f.Offer(paused: true), out outcome), outcome.Error.HasValue ? outcome.Error.Value.ToString() : "");
            f.ReconcileDone();
            Assert.AreEqual(GateState.Paused, f.Gate.State);

            WorldMessage obs;
            ContractError err;
            Assert.IsFalse(f.Gate.OpenWindow(new CaptureSnapshot { Frame = "f1", PoseSeq = 1, Seq = -1, SimMs = 0 }, 8000, out obs, out err));
            Assert.AreEqual(ErrorCode.InvalidState, err.Code);

            Assert.IsTrue(f.Gate.Resume(out err), err.ToString());
            Assert.AreEqual(GateState.Reconciling, f.Gate.State);
            f.ReconcileDone();
            Assert.AreEqual(GateState.Ready, f.Gate.State);
            f.Tick(0);
            f.Open(0, 0);
        }

        [Test]
        public void P0_5_Reconcile_LostAck_ReplaysPendingResult_EvenWhenLaterTicksWereProcessed()
        {
            var f = new Fx();
            f.ConnectReady();
            f.Tick(0);
            var obs = f.Open(0, 0);
            AssertAccepted(f, obs, Interact());
            WorldMessage result;
            ContractError err;
            Assert.IsTrue(f.Gate.CompleteOperation("applied", None(), 200, 1, out result, out err), err.ToString());
            f.Tick(400); // seq 3; pending result stays seq 2

            Assert.IsTrue(f.Gate.Disconnect(out err), err.ToString());
            var outcome = f.Connect(processed: 3, sim: 400);
            Assert.AreEqual(1, outcome.Replays.Count, "lost ACK must be replayed for comparison even when service processed later ticks");
            Assert.AreEqual(MessageKind.Replay, outcome.Replays[0].Kind);
            Assert.AreEqual(MessageKind.Result, outcome.Replays[0].Record.Kind);
            Assert.AreEqual(2, outcome.Replays[0].Record.Seq);
            f.ReconcileDone();
            Assert.AreEqual(GateState.AwaitingAck, f.Gate.State);

            List<WorldMessage> replays;
            Assert.IsTrue(f.Gate.HandleReconcile(Reconcile(f, 3), out replays, out err), err.ToString());
            Assert.AreEqual(1, replays.Count);
            Assert.AreEqual(2, replays[0].Record.Seq);
            Assert.AreEqual(MessageKind.Result, replays[0].Record.Kind);

            Assert.IsTrue(f.Gate.ReceiveAck(Wire(f.Ack(result)), out err), err.ToString());
            Assert.AreEqual(GateState.Ready, f.Gate.State);

            // After the ack there is nothing to repeat.
            Assert.IsTrue(f.Gate.HandleReconcile(Reconcile(f, 3), out replays, out err), err.ToString());
            Assert.AreEqual(0, replays.Count);
        }

        [Test]
        public void P0_5_Reconcile_DeliversMissingInOrder_ThenOpenResultForComparison()
        {
            var f = new Fx();
            f.ConnectReady();
            f.Tick(0);
            var obs = f.Open(0, 0);
            AssertAccepted(f, obs, Interact());
            WorldMessage result;
            ContractError err;
            Assert.IsTrue(f.Gate.CompleteOperation("no_effect", None(), 200, 1, out result, out err), err.ToString());
            f.Tick(400);

            List<WorldMessage> replays;
            Assert.IsTrue(f.Gate.HandleReconcile(Reconcile(f, 0), out replays, out err), err.ToString());
            Assert.AreEqual(3, replays.Count);
            Assert.AreEqual(1, replays[0].Record.Seq);
            Assert.AreEqual(MessageKind.Accept, replays[0].Record.Kind);
            Assert.AreEqual(2, replays[1].Record.Seq);
            Assert.AreEqual(MessageKind.Result, replays[1].Record.Kind);
            Assert.AreEqual(3, replays[2].Record.Seq);
            Assert.AreEqual(MessageKind.Tick, replays[2].Record.Kind);

            Assert.IsTrue(f.Gate.HandleReconcile(Reconcile(f, 2), out replays, out err), err.ToString());
            Assert.AreEqual(2, replays.Count);
            Assert.AreEqual(3, replays[0].Record.Seq, "missing records come first");
            Assert.AreEqual(2, replays[1].Record.Seq, "open result is appended for comparison");
            Assert.AreEqual(MessageKind.Result, replays[1].Record.Kind);
        }

        [Test]
        public void P0_6_JournalAndPendingResult_AreDefensiveCopies()
        {
            var f = new Fx();
            f.ConnectReady();
            WorldMessage tick = f.Tick(0);

            // Mutating the returned tick must not change the stored record.
            tick.SimMs = 999;
            Assert.AreEqual(0, f.Gate.LastSimMs);
            Assert.AreEqual(0, f.Gate.Journal[0].SimMs);
            // Mutating objects read from the journal must not change the gate either.
            f.Gate.Journal[0].SimMs = 777;
            Assert.AreEqual(0, f.Gate.Journal[0].SimMs);

            var obs = f.Open(0, 0);
            var proposal = Fx.Propose(obs, Go(1.0));
            ContractError err;
            Assert.AreEqual(ProposalDisposition.Accepted, f.Gate.ReceivePropose(proposal, out err), err.ToString());
            // Mutating the propose action after acceptance must not change the accepted command.
            proposal.Action.DistanceM = 1.9;
            Assert.AreEqual(ProposalDisposition.Duplicate, f.Gate.ReceivePropose(Wire(Fx.Propose(obs, Go(1.0))), out err));

            WorldMessage result;
            Assert.IsTrue(f.Gate.CompleteOperation("applied", None(), 200, 1, out result, out err), err.ToString());
            result.Seq = 42;
            result.Status = "tampered";
            Assert.AreEqual(2, f.Gate.PendingResult.Seq);
            Assert.AreEqual("applied", f.Gate.PendingResult.Status);
            f.Gate.PendingResult.Seq = 7;
            Assert.AreEqual(2, f.Gate.PendingResult.Seq);
            Assert.AreEqual(2, f.Gate.Journal[2].Seq);
            Assert.AreEqual("applied", f.Gate.Journal[2].Status);
        }

        [Test]
        public void AppendProgress_WithNegativePose_IsRejected()
        {
            var f = new Fx();
            f.ConnectReady();
            f.Tick(0);
            var obs = f.Open(0, 0);
            AssertAccepted(f, obs, Interact());
            WorldMessage msg;
            ContractError err;
            Assert.IsFalse(f.Gate.AppendProgress(new CaptureSnapshot { Frame = "f1", PoseSeq = -1, Seq = 0, SimMs = 0 }, None(), 20, out msg, out err));
            Assert.AreEqual(ErrorCode.BadValue, err.Code);
            Assert.AreEqual(1, f.Gate.LastSeq);
            Assert.AreEqual(GateState.Executing, f.Gate.State);
        }

        [Test]
        public void StartTick_FirstEventMustBeTickAtSimZero()
        {
            var f = new Fx();
            f.ConnectReady();

            WorldMessage tick;
            ContractError err;
            Assert.IsFalse(f.Gate.AppendTick(18200, out tick, out err));
            Assert.AreEqual(ErrorCode.BadValue, err.Code);
            Assert.AreEqual(-1, f.Gate.LastSeq);

            Assert.IsTrue(f.Gate.AppendTick(0, out tick, out err), err.ToString());
            Assert.AreEqual(0, tick.Seq);
            Assert.AreEqual(0, tick.FromMs);
            Assert.AreEqual(0, tick.SimMs);
        }
    }
}
