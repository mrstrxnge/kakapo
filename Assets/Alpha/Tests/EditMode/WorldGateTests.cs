using System.Collections.Generic;
using NUnit.Framework;
using Alpha.Contract;

namespace Alpha.Tests.EditMode
{
    public class WorldGateTests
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

            public HandshakeOffer Offer(long processed = -1, long sim = 0, string openOp = null, string profile = null, int version = 1)
            {
                return new HandshakeOffer
                {
                    Version = version,
                    World = Config.World,
                    Revision = Config.Revision,
                    Line = Config.Line,
                    ProfileKey = profile ?? Config.ProfileKey,
                    ServiceProcessedSeq = processed,
                    ServiceSimMs = sim,
                    ServiceOpenOp = openOp,
                };
            }

            public ConnectOutcome Connect(long processed = -1, long sim = 0, string openOp = null, string profile = null, int version = 1)
            {
                ConnectOutcome outcome;
                bool ok = Gate.Connect(Offer(processed, sim, openOp, profile, version), out outcome);
                Assert.IsTrue(ok, outcome.Error.HasValue ? outcome.Error.Value.ToString() : "connect failed");
                return outcome;
            }

            public void ReconcileDone()
            {
                ContractError err;
                Assert.IsTrue(Gate.ConfirmReconciled(out err), err.ToString());
            }

            public void ConnectReady(long processed = -1, long sim = 0, string openOp = null)
            {
                Connect(processed, sim, openOp);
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
                Assert.IsNotNull(obs);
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

            public WorldMessage Ack(WorldMessage result, long? seq = null, string session = null, long? generation = null)
            {
                return new WorldMessage
                {
                    Kind = MessageKind.Ack,
                    Session = session ?? Gate.Session,
                    World = Config.World,
                    Revision = Config.Revision,
                    Line = Config.Line,
                    Generation = generation ?? Gate.Generation,
                    Op = result.Op,
                    Seq = seq ?? result.Seq,
                };
            }
        }

        private static ActionSpec Interact() => new ActionSpec { Kind = "interagieren" };
        private static ActionSpec Go(double m) => new ActionSpec { Kind = "gehen", DistanceM = m };
        private static ActionSpec Turn(double deg) => new ActionSpec { Kind = "drehen", Degrees = deg };
        private static ActionSpec Glance(double yaw, double pitch) => new ActionSpec { Kind = "schauen", YawDeg = yaw, PitchDeg = pitch };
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

        [Test]
        public void FreshGate_StartsDisconnected()
        {
            var f = new Fx();
            Assert.AreEqual(GateState.Disconnected, f.Gate.State);
            Assert.AreEqual(-1, f.Gate.LastSeq);
            Assert.AreEqual(0, f.Gate.LastSimMs);
            Assert.IsNull(f.Gate.Session);
        }

        [Test]
        public void Connect_ThenConfirm_ReachesReady()
        {
            var f = new Fx();
            var outcome = f.Connect();
            Assert.AreEqual("s1", outcome.Session);
            Assert.AreEqual(1, outcome.Generation);
            Assert.AreEqual(0, outcome.Replays.Count);
            Assert.AreEqual(GateState.Reconciling, f.Gate.State);
            f.ReconcileDone();
            Assert.AreEqual(GateState.Ready, f.Gate.State);
            Assert.AreEqual("s1", f.Gate.Session);
            Assert.AreEqual(1, f.Gate.Generation);
        }

        [Test]
        public void Connect_ForeignProfile_Rejected()
        {
            var f = new Fx();
            ConnectOutcome outcome;
            Assert.IsFalse(f.Gate.Connect(f.Offer(profile: "p2"), out outcome));
            Assert.AreEqual(ErrorCode.BindingMismatch, outcome.Error.Value.Code);
            Assert.AreEqual(GateState.Disconnected, f.Gate.State);
            Assert.IsNull(f.Gate.Session);
        }

        [Test]
        public void Connect_WrongVersion_Rejected()
        {
            var f = new Fx();
            ConnectOutcome outcome;
            Assert.IsFalse(f.Gate.Connect(f.Offer(version: 2), out outcome));
            Assert.AreEqual(ErrorCode.UnknownVersion, outcome.Error.Value.Code);
            Assert.AreEqual(GateState.Disconnected, f.Gate.State);
        }

        [Test]
        public void Connect_ServiceAhead_LocksReconciliation()
        {
            var f = new Fx();
            ConnectOutcome outcome;
            Assert.IsFalse(f.Gate.Connect(f.Offer(processed: 0, sim: 0), out outcome));
            Assert.AreEqual(ErrorCode.ReconcileConflict, outcome.Error.Value.Code);
            Assert.AreEqual(GateState.Reconciling, f.Gate.State);
            Assert.IsTrue(f.Gate.Blocked);
            ContractError err;
            Assert.IsFalse(f.Gate.ConfirmReconciled(out err));
            Assert.AreEqual(GateState.Reconciling, f.Gate.State);
        }

        [Test]
        public void Connect_SimTimeMismatch_LocksReconciliation()
        {
            var f = new Fx();
            f.ConnectReady();
            f.Tick(0);
            f.Tick(100);
            ContractError derr;
            Assert.IsTrue(f.Gate.Disconnect(out derr), derr.ToString());
            ConnectOutcome outcome;
            Assert.IsFalse(f.Gate.Connect(f.Offer(processed: 0, sim: 50), out outcome));
            Assert.AreEqual(ErrorCode.ReconcileConflict, outcome.Error.Value.Code);
            Assert.IsTrue(f.Gate.Blocked);
        }

        [Test]
        public void Connect_UnknownServiceOpenOp_Locks()
        {
            var f = new Fx();
            f.ConnectReady();
            f.Tick(0);
            ContractError derr;
            Assert.IsTrue(f.Gate.Disconnect(out derr));
            ConnectOutcome outcome;
            Assert.IsFalse(f.Gate.Connect(f.Offer(processed: 0, sim: 0, openOp: "o9"), out outcome));
            Assert.AreEqual(ErrorCode.ReconcileConflict, outcome.Error.Value.Code);
        }

        [Test]
        public void Connect_KnownServiceOpenOp_Accepted_AndResultReplayed()
        {
            var f = new Fx();
            f.ConnectReady();
            f.Tick(0);
            var obs = f.Open(0, 0);
            AssertAccepted(f, obs, Interact());
            WorldMessage result;
            ContractError err;
            Assert.IsTrue(f.Gate.CompleteOperation("applied", new Sensed { Contact = true, Load = "present" }, 200, 1, out result, out err), err.ToString());
            Assert.IsTrue(f.Gate.Disconnect(out err));
            var outcome = f.Connect(processed: 0, sim: 0, openOp: obs.Op);
            Assert.AreEqual(2, outcome.Replays.Count);
            Assert.AreEqual(MessageKind.Accept, outcome.Replays[0].Record.Kind);
            Assert.AreEqual(1, outcome.Replays[0].Record.Seq);
            Assert.AreEqual(MessageKind.Result, outcome.Replays[1].Record.Kind);
            Assert.AreEqual(2, outcome.Replays[1].Record.Seq);
            f.ReconcileDone();
            Assert.AreEqual(GateState.AwaitingAck, f.Gate.State);
        }

        [Test]
        public void Observe_RequiresPersistedStartEvent()
        {
            var f = new Fx();
            f.ConnectReady();
            WorldMessage obs;
            ContractError err;
            Assert.IsFalse(f.Gate.OpenWindow(new CaptureSnapshot { Frame = "f1", PoseSeq = 1, Seq = -1, SimMs = 0 }, 8000, out obs, out err));
            Assert.AreEqual(ErrorCode.BadValue, err.Code);
            Assert.AreEqual(GateState.Ready, f.Gate.State);
        }

        [Test]
        public void OpenWindow_BuildsObserve_AndReservesOp()
        {
            var f = new Fx();
            f.ConnectReady();
            var tick = f.Tick(0);
            Assert.AreEqual(0, tick.Seq);
            var obs = f.Open(0, 0, frame: "f1", pose: 3, remaining: 8000);
            Assert.AreEqual(MessageKind.Observe, obs.Kind);
            Assert.AreEqual("s1", obs.Session);
            Assert.AreEqual("w2", obs.World);
            Assert.AreEqual("r3", obs.Revision);
            Assert.AreEqual("b1", obs.Line);
            Assert.AreEqual(1, obs.Generation);
            Assert.AreEqual(0, obs.Seq);
            Assert.AreEqual("f1", obs.Frame);
            Assert.AreEqual(3, obs.PoseSeq);
            Assert.AreEqual("o1", obs.Op);
            Assert.AreEqual(0, obs.SimMs);
            Assert.AreEqual(8000, obs.RemainingMs);
            Assert.AreEqual("png", obs.Image.Format);
            Assert.AreEqual(448, obs.Image.Width);
            Assert.AreEqual(336, obs.Image.Height);
            Assert.AreEqual(GateState.AwaitingChoice, f.Gate.State);
            var wired = Wire(obs);
            Assert.AreEqual(obs.Op, wired.Op);
            Assert.AreEqual(obs.Seq, wired.Seq);
        }

        [Test]
        public void Propose_Valid_Accepted_ThenExecuting()
        {
            var f = new Fx();
            f.ConnectReady();
            f.Tick(0);
            var obs = f.Open(0, 0);
            ContractError err;
            var d = f.Gate.ReceivePropose(Wire(Fx.Propose(obs, Interact())), out err);
            Assert.AreEqual(ProposalDisposition.Accepted, d, err.ToString());
            Assert.AreEqual(GateState.Executing, f.Gate.State);
        }

        [Test]
        public void Propose_WrongSession_Rejected()
        {
            var f = new Fx();
            f.ConnectReady();
            f.Tick(0);
            var obs = f.Open(0, 0);
            var p = Fx.Propose(obs, Interact());
            p.Session = "s999";
            ContractError err;
            Assert.AreEqual(ProposalDisposition.Rejected, f.Gate.ReceivePropose(p, out err));
            Assert.AreEqual(ErrorCode.StaleSession, err.Code);
            Assert.AreEqual(GateState.AwaitingChoice, f.Gate.State);
        }

        [Test]
        public void Propose_WrongGeneration_Rejected()
        {
            var f = new Fx();
            f.ConnectReady();
            f.Tick(0);
            var obs = f.Open(0, 0);
            var p = Fx.Propose(obs, Interact());
            p.Generation = 9;
            ContractError err;
            Assert.AreEqual(ProposalDisposition.Rejected, f.Gate.ReceivePropose(p, out err));
            Assert.AreEqual(ErrorCode.StaleGeneration, err.Code);
            Assert.AreEqual(GateState.AwaitingChoice, f.Gate.State);
        }

        [Test]
        public void Propose_WrongBaseSeq_Rejected_WindowStaysOpen()
        {
            var f = new Fx();
            f.ConnectReady();
            f.Tick(0);
            var obs = f.Open(0, 0);
            var bad = Fx.Propose(obs, Interact());
            bad.BaseSeq = 99;
            ContractError err;
            Assert.AreEqual(ProposalDisposition.Rejected, f.Gate.ReceivePropose(bad, out err));
            Assert.AreEqual(ErrorCode.StaleWindow, err.Code);
            Assert.AreEqual(GateState.AwaitingChoice, f.Gate.State);
            AssertAccepted(f, obs, Interact());
            Assert.AreEqual(GateState.Executing, f.Gate.State);
        }

        [Test]
        public void Propose_AfterDeadline_ExpiresWindow()
        {
            var f = new Fx();
            f.ConnectReady();
            f.Tick(0);
            var obs = f.Open(0, 0, remaining: 8000);
            f.Clock.Advance(8001);
            ContractError err;
            var d = f.Gate.ReceivePropose(Wire(Fx.Propose(obs, Interact())), out err);
            Assert.AreEqual(ProposalDisposition.Rejected, d);
            Assert.AreEqual(ErrorCode.DeadlineExpired, err.Code);
            Assert.AreEqual(GateState.Ready, f.Gate.State);
            Assert.AreEqual(0, f.Gate.LastSeq);
        }

        [Test]
        public void Poll_ClosesWindowOnlyAfterDeadline()
        {
            var f = new Fx();
            f.ConnectReady();
            f.Tick(0);
            var obs = f.Open(0, 0, remaining: 8000);
            f.Clock.Advance(8000);
            WindowClosedInfo closed;
            Assert.IsFalse(f.Gate.Poll(out closed));
            Assert.AreEqual(GateState.AwaitingChoice, f.Gate.State);
            f.Clock.Advance(1);
            Assert.IsTrue(f.Gate.Poll(out closed));
            Assert.AreEqual(obs.Op, closed.Op);
            Assert.AreEqual(WindowCloseReason.Timeout, closed.Reason);
            Assert.AreEqual(GateState.Ready, f.Gate.State);
        }

        [Test]
        public void CloseWindowWithoutProposal_NoSequenceConsumed_NextOpFresh()
        {
            var f = new Fx();
            f.ConnectReady();
            f.Tick(0);
            var obs1 = f.Open(0, 0);
            ContractError err;
            Assert.IsTrue(f.Gate.CloseWindowWithoutProposal(out err), err.ToString());
            Assert.AreEqual(GateState.Ready, f.Gate.State);
            Assert.AreEqual(0, f.Gate.LastSeq);
            var obs2 = f.Open(0, 0, frame: "f2", pose: 2);
            Assert.AreEqual("o2", obs2.Op);
            Assert.AreNotEqual(obs1.Op, obs2.Op);
        }

        [Test]
        public void DuplicatePropose_SameContent_IsIdempotent()
        {
            var f = new Fx();
            f.ConnectReady();
            f.Tick(0);
            var obs = f.Open(0, 0);
            var p = Wire(Fx.Propose(obs, Go(1.0)));
            ContractError err;
            Assert.AreEqual(ProposalDisposition.Accepted, f.Gate.ReceivePropose(p, out err), err.ToString());
            Assert.AreEqual(ProposalDisposition.Duplicate, f.Gate.ReceivePropose(p, out err));
            WorldMessage result;
            Assert.IsTrue(f.Gate.CompleteOperation("applied", None(), 1000, 2, out result, out err), err.ToString());
            Assert.AreEqual(GateState.AwaitingAck, f.Gate.State);
            Assert.AreEqual(ProposalDisposition.Duplicate, f.Gate.ReceivePropose(p, out err));
            Assert.AreEqual(3, f.Gate.Journal.Count);
            Assert.AreEqual(GateState.AwaitingAck, f.Gate.State);
        }

        [Test]
        public void SameOp_DifferentAction_IsProtocolConflict_AndLocks()
        {
            var f = new Fx();
            f.ConnectReady();
            f.Tick(0);
            var obs = f.Open(0, 0);
            AssertAccepted(f, obs, Go(1.0));
            var changed = Fx.Propose(obs, Go(0.5));
            ContractError err;
            Assert.AreEqual(ProposalDisposition.Rejected, f.Gate.ReceivePropose(changed, out err));
            Assert.AreEqual(ErrorCode.ProtocolConflict, err.Code);
            Assert.IsTrue(f.Gate.Blocked);
            Assert.AreEqual(GateState.Locked, f.Gate.State);
            Assert.AreEqual(ProposalDisposition.Rejected, f.Gate.ReceivePropose(Fx.Propose(obs, Go(1.0)), out err));
            Assert.AreEqual(ErrorCode.ProtocolConflict, err.Code);
        }

        [Test]
        public void Ack_AfterResult_ClosesDelivery_ReturnsReady()
        {
            var f = new Fx();
            f.ConnectReady();
            f.Tick(0);
            var obs = f.Open(0, 0);
            AssertAccepted(f, obs, Interact());
            f.Clock.Advance(200);
            WorldMessage result;
            ContractError err;
            Assert.IsTrue(f.Gate.CompleteOperation("applied", new Sensed { Contact = true, Load = "present" }, 400, 2, out result, out err), err.ToString());
            Assert.AreEqual(MessageKind.Result, result.Kind);
            Assert.AreEqual(2, result.Seq);
            Assert.AreEqual(0, result.FromMs);
            Assert.AreEqual(400, result.SimMs);
            Assert.AreEqual(0, result.BaseSeq);
            Assert.AreEqual(1, result.Generation);
            Assert.AreEqual(GateState.AwaitingAck, f.Gate.State);
            Assert.IsTrue(f.Gate.ReceiveAck(Wire(f.Ack(result)), out err), err.ToString());
            Assert.AreEqual(GateState.Ready, f.Gate.State);
            Assert.IsFalse(f.Gate.HasPendingResult);
        }

        [Test]
        public void Ack_WrongSeq_IsNoPendingAck_AndPendingStays()
        {
            var f = new Fx();
            f.ConnectReady();
            f.Tick(0);
            var obs = f.Open(0, 0);
            AssertAccepted(f, obs, Interact());
            WorldMessage result;
            ContractError err;
            Assert.IsTrue(f.Gate.CompleteOperation("no_effect", None(), 200, 1, out result, out err));
            Assert.IsFalse(f.Gate.ReceiveAck(f.Ack(result, seq: result.Seq + 1), out err));
            Assert.AreEqual(ErrorCode.NoPendingAck, err.Code);
            Assert.AreEqual(GateState.AwaitingAck, f.Gate.State);
            Assert.IsTrue(f.Gate.ReceiveAck(f.Ack(result), out err), err.ToString());
            Assert.AreEqual(GateState.Ready, f.Gate.State);
        }

        [Test]
        public void StaleAck_FromOldSession_Rejected_NewSessionAckCloses()
        {
            var f = new Fx();
            f.ConnectReady();
            f.Tick(0);
            var obs = f.Open(0, 0);
            AssertAccepted(f, obs, Interact());
            WorldMessage result;
            ContractError err;
            Assert.IsTrue(f.Gate.CompleteOperation("applied", None(), 200, 1, out result, out err));
            var oldAck = f.Ack(result);
            Assert.IsTrue(f.Gate.Disconnect(out err));

            var outcome = f.Connect(processed: 0, sim: 0);
            Assert.AreEqual("s2", outcome.Session);
            Assert.AreEqual(2, outcome.Replays.Count);
            f.ReconcileDone();
            Assert.AreEqual(GateState.AwaitingAck, f.Gate.State);

            Assert.IsFalse(f.Gate.ReceiveAck(oldAck, out err));
            Assert.AreEqual(ErrorCode.StaleSession, err.Code);
            Assert.AreEqual(GateState.AwaitingAck, f.Gate.State);

            Assert.IsTrue(f.Gate.ReceiveAck(f.Ack(result), out err), err.ToString());
            Assert.AreEqual(GateState.Ready, f.Gate.State);
        }

        [Test]
        public void Reconcile_AfterLostAck_ReplaysResultForComparison()
        {
            var f = new Fx();
            f.ConnectReady();
            f.Tick(0);
            var obs = f.Open(0, 0);
            AssertAccepted(f, obs, Interact());
            WorldMessage result;
            ContractError err;
            Assert.IsTrue(f.Gate.CompleteOperation("applied", None(), 200, 1, out result, out err));
            Assert.IsTrue(f.Gate.Disconnect(out err));

            // service processed seq 2 (accept + result) but the ack got lost
            var outcome = f.Connect(processed: 2, sim: 200);
            // Lost ACK: the open result is replayed for comparison right in the handshake.
            Assert.AreEqual(1, outcome.Replays.Count);
            Assert.AreEqual(MessageKind.Result, outcome.Replays[0].Record.Kind);
            Assert.AreEqual(2, outcome.Replays[0].Record.Seq);
            f.ReconcileDone();
            Assert.AreEqual(GateState.AwaitingAck, f.Gate.State);

            var rec = new WorldMessage
            {
                Kind = MessageKind.Reconcile, Session = f.Gate.Session, World = f.Config.World,
                Revision = f.Config.Revision, Line = f.Config.Line, Generation = f.Gate.Generation,
                AfterSeq = 1, Op = result.Op, HasOp = true,
            };
            List<WorldMessage> replays;
            Assert.IsTrue(f.Gate.HandleReconcile(Wire(rec), out replays, out err), err.ToString());
            Assert.AreEqual(1, replays.Count);
            Assert.AreEqual(MessageKind.Replay, replays[0].Kind);
            Assert.AreEqual(result.Seq, replays[0].Record.Seq);
            Assert.AreEqual(result.Op, replays[0].Record.Op);
            Assert.IsTrue(f.Gate.ReceiveAck(Wire(f.Ack(result)), out err), err.ToString());
            Assert.AreEqual(GateState.Ready, f.Gate.State);
        }

        [Test]
        public void Reconcile_ReturnsAllMissingInOrder_AcrossTicks()
        {
            var f = new Fx();
            f.ConnectReady();
            f.Tick(0);
            f.Tick(200);
            f.Tick(400);
            ContractError err;
            Assert.IsTrue(f.Gate.Disconnect(out err));

            var outcome = f.Connect(processed: 0, sim: 0);
            Assert.AreEqual(2, outcome.Replays.Count);
            Assert.AreEqual(1, outcome.Replays[0].Record.Seq);
            Assert.AreEqual(200, outcome.Replays[0].Record.SimMs);
            Assert.AreEqual(2, outcome.Replays[1].Record.Seq);
            Assert.AreEqual(400, outcome.Replays[1].Record.SimMs);
            f.ReconcileDone();

            var rec = new WorldMessage
            {
                Kind = MessageKind.Reconcile, Session = f.Gate.Session, World = f.Config.World,
                Revision = f.Config.Revision, Line = f.Config.Line, Generation = f.Gate.Generation, AfterSeq = 0,
            };
            List<WorldMessage> replays;
            Assert.IsTrue(f.Gate.HandleReconcile(rec, out replays, out err), err.ToString());
            Assert.AreEqual(2, replays.Count);
            Assert.AreEqual(1, replays[0].Record.Seq);
            Assert.AreEqual(2, replays[1].Record.Seq);

            rec.AfterSeq = 2;
            Assert.IsTrue(f.Gate.HandleReconcile(rec, out replays, out err), err.ToString());
            Assert.AreEqual(0, replays.Count);
        }

        [Test]
        public void Reconcile_AheadOfWorld_Locks()
        {
            var f = new Fx();
            f.ConnectReady();
            f.Tick(0);
            var rec = new WorldMessage
            {
                Kind = MessageKind.Reconcile, Session = f.Gate.Session, World = f.Config.World,
                Revision = f.Config.Revision, Line = f.Config.Line, Generation = f.Gate.Generation, AfterSeq = 5,
            };
            List<WorldMessage> replays;
            ContractError err;
            Assert.IsFalse(f.Gate.HandleReconcile(rec, out replays, out err));
            Assert.AreEqual(ErrorCode.ReconcileConflict, err.Code);
            Assert.IsTrue(f.Gate.Blocked);
            Assert.IsFalse(f.Gate.HandleReconcile(rec, out replays, out err));
        }

        [Test]
        public void Tick_MustNotDecreaseSimTime()
        {
            var f = new Fx();
            f.ConnectReady();
            f.Tick(0);
            f.Tick(100);
            WorldMessage t;
            ContractError err;
            Assert.IsFalse(f.Gate.AppendTick(50, out t, out err));
            Assert.AreEqual(ErrorCode.BadValue, err.Code);
            Assert.IsTrue(f.Gate.AppendTick(100, out t, out err), err.ToString());
            Assert.AreEqual(2, t.Seq);
            Assert.AreEqual(100, t.FromMs);
        }

        [Test]
        public void Tick_DoesNotInvalidateOpenWindow()
        {
            var f = new Fx();
            f.ConnectReady();
            f.Tick(0);
            var obs = f.Open(0, 0);
            var tick = f.Tick(200);
            Assert.AreEqual(1, tick.Seq);
            Assert.AreEqual(GateState.AwaitingChoice, f.Gate.State);
            AssertAccepted(f, obs, Turn(30));
            Assert.AreEqual(GateState.Executing, f.Gate.State);
        }

        [Test]
        public void Progress_ThenResult_ShareOp_OwnSeq()
        {
            var f = new Fx();
            f.ConnectReady();
            f.Tick(0);
            var obs = f.Open(0, 0);
            AssertAccepted(f, obs, Go(1.0));
            WorldMessage progress;
            ContractError err;
            Assert.IsTrue(f.Gate.AppendProgress(new CaptureSnapshot { Frame = obs.Frame, PoseSeq = 2, Seq = 0, SimMs = 100 }, new Sensed { Load = "present" }, 100, out progress, out err), err.ToString());
            Assert.AreEqual(MessageKind.Progress, progress.Kind);
            Assert.AreEqual(2, progress.Seq);
            Assert.AreEqual(0, progress.FromMs);
            Assert.AreEqual(obs.Op, progress.Op);
            Assert.AreEqual("f1", progress.Frame);
            Assert.AreEqual(2, progress.PoseSeq);
            Assert.AreEqual(GateState.Executing, f.Gate.State);

            WorldMessage result;
            Assert.IsTrue(f.Gate.CompleteOperation("applied", new Sensed { Load = "present" }, 300, 3, out result, out err), err.ToString());
            Assert.AreEqual(3, result.Seq);
            Assert.AreEqual(100, result.FromMs);
            Assert.AreEqual(300, result.SimMs);
            Assert.AreEqual(obs.Op, result.Op);
            Assert.AreEqual(3, result.PoseSeq);
            Assert.AreEqual(GateState.AwaitingAck, f.Gate.State);
            Assert.AreEqual(4, f.Gate.Journal.Count);
        }

        [Test]
        public void Pause_VoidsWindow_BumpsGeneration_ResumeNeedsFreshWindow()
        {
            var f = new Fx();
            f.ConnectReady();
            f.Tick(0);
            var obs = f.Open(0, 0);
            ContractError err;
            Assert.IsTrue(f.Gate.Pause(out err), err.ToString());
            Assert.AreEqual(GateState.Paused, f.Gate.State);
            Assert.AreEqual(2, f.Gate.Generation);
            Assert.IsNull(f.Gate.OpenOp);

            var old = Fx.Propose(obs, Interact());
            Assert.AreEqual(ProposalDisposition.Rejected, f.Gate.ReceivePropose(old, out err));
            Assert.AreEqual(ErrorCode.StaleGeneration, err.Code);

            var fresh = Fx.Propose(obs, Interact());
            fresh.Generation = 2;
            Assert.AreEqual(ProposalDisposition.Rejected, f.Gate.ReceivePropose(fresh, out err));
            Assert.AreEqual(ErrorCode.InvalidState, err.Code);

            Assert.IsTrue(f.Gate.Resume(out err), err.ToString());
            Assert.AreEqual(GateState.Reconciling, f.Gate.State);
            Assert.AreEqual(3, f.Gate.Generation);
            f.ReconcileDone();
            Assert.AreEqual(GateState.Ready, f.Gate.State);

            var obs2 = f.Open(0, 0, frame: "f2", pose: 2);
            Assert.AreEqual(3, obs2.Generation);
            AssertAccepted(f, obs2, Interact());
            Assert.AreEqual(GateState.Executing, f.Gate.State);
        }

        [Test]
        public void Pause_DuringExecuting_AbortedResultKeepsOriginGeneration()
        {
            var f = new Fx();
            f.ConnectReady();
            f.Tick(0);
            var obs = f.Open(0, 0);
            AssertAccepted(f, obs, Go(2.0));
            ContractError err;
            Assert.IsTrue(f.Gate.Pause(out err), err.ToString());
            Assert.AreEqual(GateState.Paused, f.Gate.State);
            Assert.AreEqual(2, f.Gate.Generation);

            WorldMessage result;
            Assert.IsTrue(f.Gate.CompleteOperation("aborted", new Sensed { Contact = false, Load = "none" }, 500, 2, out result, out err), err.ToString());
            Assert.AreEqual(1, result.Generation);
            Assert.AreEqual("aborted", result.Status);
            Assert.AreEqual(GateState.Paused, f.Gate.State);

            Assert.IsTrue(f.Gate.Resume(out err), err.ToString());
            Assert.AreEqual(3, f.Gate.Generation);
            f.ReconcileDone();
            Assert.AreEqual(GateState.AwaitingAck, f.Gate.State);
            Assert.IsTrue(f.Gate.ReceiveAck(f.Ack(result), out err), err.ToString());
            Assert.AreEqual(GateState.Ready, f.Gate.State);
        }

        [Test]
        public void Stop_NoResume_RestartKeepsJournalAndSequence()
        {
            var f = new Fx();
            f.ConnectReady();
            f.Tick(0);
            f.Tick(100);
            ContractError err;
            Assert.IsTrue(f.Gate.Stop(out err), err.ToString());
            Assert.AreEqual(GateState.Stopped, f.Gate.State);
            Assert.IsFalse(f.Gate.Resume(out err));
            Assert.AreEqual(ErrorCode.InvalidState, err.Code);
            Assert.IsFalse(f.Gate.Disconnect(out err));
            Assert.IsTrue(f.Gate.Restart(out err), err.ToString());
            Assert.AreEqual(GateState.Disconnected, f.Gate.State);

            var outcome = f.Connect(processed: 1, sim: 100);
            Assert.AreEqual("s2", outcome.Session);
            Assert.AreEqual(1, outcome.Generation);
            Assert.AreEqual(0, outcome.Replays.Count);
            f.ReconcileDone();
            Assert.AreEqual(GateState.Ready, f.Gate.State);
            var tick = f.Tick(200);
            Assert.AreEqual(2, tick.Seq);
            Assert.AreEqual("s2", tick.Session);
            Assert.AreEqual(1, tick.Generation);
        }

        [Test]
        public void Disconnect_KeepsPauseMemory()
        {
            var f = new Fx();
            f.ConnectReady();
            f.Tick(0);
            ContractError err;
            Assert.IsTrue(f.Gate.Pause(out err), err.ToString());
            Assert.IsTrue(f.Gate.Disconnect(out err), err.ToString());
            Assert.AreEqual(GateState.Disconnected, f.Gate.State);
            f.ConnectReady(processed: 0, sim: 0);
            Assert.AreEqual(GateState.Paused, f.Gate.State);
            Assert.IsTrue(f.Gate.Resume(out err), err.ToString());
            Assert.AreEqual(GateState.Reconciling, f.Gate.State);
            f.ReconcileDone();
            Assert.AreEqual(GateState.Ready, f.Gate.State);
        }

        [Test]
        public void Disconnect_VoidsChoiceWindow_KeepsExecutingForFinalize()
        {
            var f = new Fx();
            f.ConnectReady();
            f.Tick(0);
            var obs = f.Open(0, 0);
            ContractError err;
            Assert.IsTrue(f.Gate.Disconnect(out err), err.ToString());
            var outcome = f.Connect(processed: 0, sim: 0, openOp: obs.Op);
            Assert.AreEqual(0, outcome.Replays.Count);
            f.ReconcileDone();
            Assert.AreEqual(GateState.Ready, f.Gate.State);

            // now an operation started, then connection lost mid-execution
            var obs2 = f.Open(0, 0, frame: "f2", pose: 2);
            AssertAccepted(f, obs2, Go(2.0));
            Assert.IsTrue(f.Gate.Disconnect(out err), err.ToString());
            f.Connect(processed: 0, sim: 0, openOp: obs2.Op);
            // Reconciliation must not silently resume the old action: finalize it first.
            ContractError cerr;
            Assert.IsFalse(f.Gate.ConfirmReconciled(out cerr));
            Assert.AreEqual(ErrorCode.InvalidState, cerr.Code);
            WorldMessage result;
            Assert.IsTrue(f.Gate.CompleteOperation("aborted", None(), 0, 2, out result, out err), err.ToString());
            Assert.AreEqual(obs2.Op, result.Op);
            Assert.AreEqual(GateState.Reconciling, f.Gate.State);
            f.ReconcileDone();
            Assert.AreEqual(GateState.AwaitingAck, f.Gate.State);
        }

        [Test]
        public void GateMessages_SurviveWireRoundTrip()
        {
            var f = new Fx();
            f.ConnectReady();
            var tick = Wire(f.Tick(0));
            Assert.AreEqual(MessageKind.Tick, tick.Kind);
            var obs = f.Open(0, 0);
            AssertAccepted(f, obs, Glance(-10, 5));
            WorldMessage result;
            ContractError err;
            Assert.IsTrue(f.Gate.CompleteOperation("no_effect", None(), 100, 1, out result, out err), err.ToString());
            var wiredResult = Wire(result);
            Assert.AreEqual(result.Seq, wiredResult.Seq);
            Assert.AreEqual(result.Op, wiredResult.Op);
            Assert.IsTrue(f.Gate.ReceiveAck(Wire(f.Ack(wiredResult)), out err), err.ToString());
            Assert.AreEqual(GateState.Ready, f.Gate.State);
        }
    }
}
