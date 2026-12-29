using System;
using System.Collections.Generic;
using System.Security.Cryptography;

namespace Alpha.Contract
{
    public interface IGateClock
    {
        long NowMs { get; }
    }

    public sealed class VirtualClock : IGateClock
    {
        public long NowMs { get; private set; }
        public void Advance(long ms)
        {
            if (ms < 0) throw new ArgumentOutOfRangeException(nameof(ms));
            NowMs += ms;
        }
        public void Set(long ms)
        {
            if (ms < 0) throw new ArgumentOutOfRangeException(nameof(ms));
            NowMs = ms;
        }
    }

    public enum GateState
    {
        Disconnected,
        Reconciling,
        Ready,
        AwaitingChoice,
        Executing,
        AwaitingAck,
        Paused,
        Stopped,
        /// <summary>Protocol/reconcile conflict: only finalizing an accepted operation, acking its result,
        /// reconciling facts and a fresh handshake (Disconnect -> Connect -> Confirm) are allowed.</summary>
        Locked,
    }

    public enum ProposalDisposition
    {
        Rejected,
        Accepted,
        Duplicate,
    }

    public enum WindowCloseReason
    {
        Timeout,
        ClosedWithoutProposal,
        Paused,
        Stopped,
        Disconnected,
    }

    public sealed class GateConfig
    {
        public string World = "w1";
        public string Revision = "r1";
        public string Line = "b1";
        public string ProfileKey = "p1";
        public long ChoiceBudgetMs = 8000;

        /// <summary>Optional durable world journal sink: every journaled record is fsynced there before the gate acts on it.</summary>
        public IWorldJournalSink Sink;
        /// <summary>Optional deterministic factories for tests; default uses random session ids and o1,o2,...</summary>
        public Func<string> SessionIdFactory;
        public Func<string> OpIdFactory;
    }

    public sealed class CaptureSnapshot
    {
        public string Frame;
        public long PoseSeq;
        public long Seq;
        public long SimMs;
        public int ImageWidth = 448;
        public int ImageHeight = 336;
    }

    /// <summary>Handshake facts supplied by the life service (out-of-band of the JSON channel).</summary>
    public sealed class HandshakeOffer
    {
        public int Version = 1;
        public string World, Revision, Line, ProfileKey;
        public long ServiceProcessedSeq = -1; // -1 = no world event processed yet
        public long ServiceSimMs;             // committed sim time at processed seq
        public string ServiceOpenOp;          // op proposed without result, or null
        public bool ServicePaused;
    }

    public sealed class ConnectOutcome
    {
        public bool Accepted;
        public string Session;
        public long Generation;
        public readonly List<WorldMessage> Replays = new List<WorldMessage>();
        public ContractError? Error;
    }

    public sealed class WindowClosedInfo
    {
        public string Op;
        public WindowCloseReason Reason;
    }

    /// <summary>Durable append target for world journal records (one record = one line, fsync before returning true).</summary>
    public interface IWorldJournalSink
    {
        bool TryAppend(WorldMessage record, out string error);
    }

    /// <summary>Derived state of a validated durable world journal (Restore contract).</summary>
    public sealed class WorldJournalState
    {
        public long LastSimMs;
        public string OpenOp;
        public WorldMessage OpenAccept;
        public WorldMessage PendingResult;
        public readonly HashSet<string> ReservedOps = new HashSet<string>();
    }

    /// <summary>
    /// The shared operation invariants of a world journal (same rules live, on restore and in the
    /// Python life journal): contiguous seq, binding, time chain, start tick at sim 0; every op is
    /// accepted exactly once; at most one op is open; progress/result require the open reservation
    /// and must match its binding (base_seq, frame, generation); every op has at most one result;
    /// no progress after the result. A validated journal is applied atomically or not at all.
    /// </summary>
    public static class WorldJournalRules
    {
        private sealed class OpInfo
        {
            public bool Done;
            public long BaseSeq;
            public string Frame;
            public long Generation;
        }

        public static bool Validate(IReadOnlyList<WorldMessage> records, GateConfig cfg, out WorldJournalState state, out ContractError error)
        {
            state = null;
            error = default;
            if (records == null) return Fail(out error, ErrorCode.BadValue, "missing journal records");
            var st = new WorldJournalState();
            var ops = new Dictionary<string, OpInfo>(StringComparer.Ordinal);
            string openOp = null;
            long last = 0;
            for (int i = 0; i < records.Count; i++)
            {
                WorldMessage r = records[i];
                if (r == null || !r.IsWorldEvent) return Fail(out error, ErrorCode.BadValue, "journal record " + i + " is not a world event");
                if (r.Seq != i) return Fail(out error, ErrorCode.BadValue, "journal seq gap at " + i + " (got " + r.Seq + ")");
                if (r.World != cfg.World || r.Revision != cfg.Revision || r.Line != cfg.Line)
                    return Fail(out error, ErrorCode.BindingMismatch, "journal record " + i + " belongs to another world binding");
                if (i == 0 && (r.Kind != MessageKind.Tick || r.SimMs != 0 || r.FromMs != 0))
                    return Fail(out error, ErrorCode.BadValue, "first journal record must be the start tick at sim_ms 0");
                if (r.FromMs != last || r.SimMs < last)
                    return Fail(out error, ErrorCode.BadValue, "journal time does not chain at seq " + i);
                WorldMessage parsed;
                ContractError perr;
                if (!MessageParser.TryParse(MessageWriter.ToJson(r), out parsed, out perr))
                    return Fail(out error, ErrorCode.BadValue, "journal record " + i + " is invalid: " + perr);

                switch (r.Kind)
                {
                    case MessageKind.Tick:
                        break;
                    case MessageKind.Accept:
                        if (r.Action == null) return Fail(out error, ErrorCode.BadValue, "accept without action at seq " + i);
                        if (ops.ContainsKey(r.Op))
                            return Fail(out error, ErrorCode.ProtocolConflict, "op '" + r.Op + "' accepted twice (seq " + i + ")");
                        if (openOp != null)
                            return Fail(out error, ErrorCode.ProtocolConflict, "operation '" + openOp + "' is still open; second accept '" + r.Op + "' refused (seq " + i + ")");
                        ops[r.Op] = new OpInfo { BaseSeq = r.BaseSeq, Frame = r.Frame, Generation = r.Generation, Done = false };
                        openOp = r.Op;
                        st.OpenAccept = r.Clone();
                        st.PendingResult = null; // an accept can only follow an acknowledged result
                        break;
                    case MessageKind.Progress:
                        {
                            OpInfo info;
                            if (!ops.TryGetValue(r.Op, out info))
                                return Fail(out error, ErrorCode.InvalidState, "progress without reserved op '" + r.Op + "' at seq " + i);
                            if (info.Done)
                                return Fail(out error, ErrorCode.InvalidState, "progress after result for op '" + r.Op + "' at seq " + i);
                            if (openOp != r.Op)
                                return Fail(out error, ErrorCode.InvalidState, "progress for op '" + r.Op + "' which is not open at seq " + i);
                            if (r.Frame != info.Frame || r.Generation != info.Generation)
                                return Fail(out error, ErrorCode.BadValue, "progress binding differs from reservation at seq " + i);
                        }
                        break;
                    case MessageKind.Result:
                        {
                            OpInfo info;
                            if (!ops.TryGetValue(r.Op, out info))
                                return Fail(out error, ErrorCode.InvalidState, "result without reserved op '" + r.Op + "' at seq " + i);
                            if (info.Done)
                                return Fail(out error, ErrorCode.ProtocolConflict, "second result for op '" + r.Op + "' at seq " + i);
                            if (openOp != r.Op)
                                return Fail(out error, ErrorCode.InvalidState, "result for op '" + r.Op + "' which is not open at seq " + i);
                            if (r.BaseSeq != info.BaseSeq || r.Frame != info.Frame || r.Generation != info.Generation)
                                return Fail(out error, ErrorCode.BadValue, "result binding differs from reservation at seq " + i);
                            info.Done = true;
                            openOp = null;
                            st.PendingResult = r.Clone();
                        }
                        break;
                }
                last = r.SimMs;
            }
            st.LastSimMs = last;
            st.OpenOp = openOp;
            if (openOp == null) st.OpenAccept = null;
            foreach (string op in ops.Keys) st.ReservedOps.Add(op);
            state = st;
            return true;
        }

        private static bool Fail(out ContractError error, ErrorCode code, string detail)
        {
            error = new ContractError(code, detail);
            return false;
        }
    }

    /// <summary>
    /// Unity side of the minimal world/service contract (handoff chapter 9).
    /// Pure state machine: no Unity types, clock injected, journal in memory.
    /// When a sink is configured, every journaled record (start/world ticks, op reservation
    /// "accept", progress, result) is committed there before the gate acts on it.
    /// </summary>
    public sealed class WorldGate
    {
        private sealed class Window
        {
            public string Op;
            public long BaseSeq;
            public string Frame;
            public long PoseSeq;
            public long Generation;
            public long DeadlineMs;
            public bool ProposalAccepted;
            public ActionSpec AcceptedAction;
            public bool Completed;
        }

        private readonly GateConfig _cfg;
        private readonly IGateClock _clock;
        private readonly List<WorldMessage> _journal = new List<WorldMessage>();
        private readonly HashSet<string> _reservedOps = new HashSet<string>();

        private GateState _state = GateState.Disconnected;
        private string _session;
        private long _generation;
        private bool _paused;
        private bool _resumeRequested;
        private ErrorCode _lockCode = ErrorCode.None;
        private bool _servicePaused;
        private long _lastSimMs;
        private long _opCounter;
        private int _sessionCounter;
        private Window _window;
        private WorldMessage _pendingResult;

        public WorldGate(GateConfig config, IGateClock clock)
        {
            if (config == null) throw new ArgumentNullException(nameof(config));
            _cfg = config;
            _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        }

        public GateConfig Config => _cfg;
        public GateState State => _state;
        public bool Blocked => _lockCode != ErrorCode.None;
        public bool IsLocked => _lockCode != ErrorCode.None;
        public ErrorCode LockCode => _lockCode;
        public string Session => _session;
        public long Generation => _generation;
        public long LastSeq => _journal.Count - 1;
        public WorldMessage LastRecord => _journal.Count == 0 ? null : _journal[_journal.Count - 1].Clone();
        public long LastSimMs => _lastSimMs;
        public string OpenOp => _window != null ? _window.Op : null;
        public string UnfinishedOp => HasUnfinishedOperation ? _window.Op : null;
        public bool HasPendingResult => _pendingResult != null;
        public WorldMessage PendingResult => _pendingResult != null ? _pendingResult.Clone() : null;
        public IReadOnlyList<WorldMessage> Journal
        {
            get
            {
                var copy = new List<WorldMessage>(_journal.Count);
                for (int i = 0; i < _journal.Count; i++) copy.Add(_journal[i].Clone());
                return copy;
            }
        }
        public bool IsPaused => _paused;

        private bool HasUnfinishedOperation => _window != null && _window.ProposalAccepted && !_window.Completed;

        private static ContractError Fail(ErrorCode code, string detail)
        {
            return new ContractError(code, detail);
        }

        /// <summary>Engages the single gate lock: no new windows, commands or time while locked.</summary>
        private void EngageLock(ErrorCode code)
        {
            _lockCode = code;
            if (_window != null && !_window.ProposalAccepted) _window = null;
            if (_state == GateState.Ready || _state == GateState.AwaitingChoice || _state == GateState.Executing ||
                _state == GateState.AwaitingAck || _state == GateState.Paused)
            {
                _state = GateState.Locked;
            }
        }

        private ContractError LockedError(string detail)
        {
            return new ContractError(_lockCode == ErrorCode.None ? ErrorCode.ProtocolConflict : _lockCode,
                "world is locked (" + _lockCode + "): " + detail);
        }

        /// <summary>
        /// Appends a journaled record: durable sink first (the single commit point), then memory.
        /// A sink failure changes nothing in the journal and locks the gate (no false success result).
        /// </summary>
        private bool AppendPersisted(WorldMessage message, out ContractError error)
        {
            error = default;
            if (_cfg.Sink != null)
            {
                string sinkError;
                if (!_cfg.Sink.TryAppend(message.Clone(), out sinkError))
                {
                    error = new ContractError(ErrorCode.StorageFailed, "world journal write failed: " + sinkError);
                    EngageLock(ErrorCode.StorageFailed);
                    return false;
                }
            }
            _journal.Add(message.Clone());
            return true;
        }

        /// <summary>
        /// Restores a gate from a durable, contiguous world journal (crash recovery). The gate ends
        /// Disconnected with Reconciling facts still to be agreed on Connect (fresh handshake).
        /// An accepted operation without a result stays open (must be finalized, never re-executed);
        /// the last result stays pending until the service acknowledges it again.
        /// </summary>
        public bool Restore(IEnumerable<WorldMessage> records, out ContractError error)
        {
            error = default;
            if (records == null) { error = Fail(ErrorCode.BadValue, "missing journal records"); return false; }
            if (_state != GateState.Disconnected || _journal.Count != 0)
            {
                error = Fail(ErrorCode.InvalidState, "restore requires a fresh, empty gate");
                return false;
            }
            var list = new List<WorldMessage>(records);
            WorldJournalState st;
            // All invariants (including the op grammar: single open op, no second accept/result,
            // no progress/result without reservation) are checked before anything is applied.
            if (!WorldJournalRules.Validate(list, _cfg, out st, out error)) return false;

            for (int i = 0; i < list.Count; i++) _journal.Add(list[i].Clone());
            _lastSimMs = st.LastSimMs;
            _reservedOps.Clear();
            foreach (string op in st.ReservedOps) _reservedOps.Add(op);
            _pendingResult = st.PendingResult != null ? st.PendingResult.Clone() : null;
            if (st.OpenAccept != null)
            {
                WorldMessage a = st.OpenAccept;
                _window = new Window
                {
                    Op = a.Op,
                    BaseSeq = a.BaseSeq,
                    Frame = a.Frame,
                    PoseSeq = a.PoseSeq,
                    Generation = a.Generation,
                    AcceptedAction = a.Action != null ? a.Action.Clone() : null,
                    ProposalAccepted = true,
                    Completed = false,
                };
            }
            else
            {
                _window = null;
            }
            return true;
        }

        /// <summary>Every outgoing message is checked against the contract parser before it may leave the gate.</summary>
        private static bool ValidateGenerated(WorldMessage message, out ContractError error)
        {
            error = default;
            WorldMessage parsed;
            ContractError perr;
            if (!MessageParser.TryParse(MessageWriter.ToJson(message), out parsed, out perr))
            {
                error = new ContractError(ErrorCode.BadValue, "gate generated an invalid message: " + perr);
                return false;
            }
            return true;
        }

        // ------------------------------------------------------------------ connect / reconcile

        public bool Connect(HandshakeOffer offer, out ConnectOutcome outcome)
        {
            outcome = new ConnectOutcome();
            if (_state != GateState.Disconnected)
            {
                outcome.Error = Fail(ErrorCode.InvalidState, "connect requires Disconnected, was " + _state);
                return false;
            }
            _lockCode = ErrorCode.None;
            _resumeRequested = false;

            if (offer == null) { outcome.Error = Fail(ErrorCode.BadValue, "missing offer"); return false; }
            _servicePaused = offer.ServicePaused;
            if (offer.Version != MessageParser.Version)
            {
                outcome.Error = Fail(ErrorCode.UnknownVersion, "protocol version " + offer.Version);
                return false;
            }
            if (!MessageParser.IsValidId(offer.World) || !MessageParser.IsValidId(offer.Revision) ||
                !MessageParser.IsValidId(offer.Line) || string.IsNullOrEmpty(offer.ProfileKey))
            {
                outcome.Error = Fail(ErrorCode.BadValue, "invalid handshake identifiers");
                return false;
            }
            if (offer.World != _cfg.World || offer.Revision != _cfg.Revision || offer.Line != _cfg.Line)
            {
                outcome.Error = Fail(ErrorCode.BindingMismatch, "handshake binding differs from world");
                return false;
            }
            if (offer.ProfileKey != _cfg.ProfileKey)
            {
                outcome.Error = Fail(ErrorCode.BindingMismatch, "handshake profile differs from line owner");
                return false;
            }

            _session = NextSessionId();
            _generation = 1;

            if (offer.ServiceOpenOp != null)
            {
                bool known = _reservedOps.Contains(offer.ServiceOpenOp) || FindOpInJournal(offer.ServiceOpenOp);
                if (!known)
                {
                    _state = GateState.Reconciling;
                    _lockCode = ErrorCode.ReconcileConflict;
                    outcome.Error = Fail(ErrorCode.ReconcileConflict, "service reports unknown open op '" + offer.ServiceOpenOp + "'");
                    return false;
                }
            }

            if (offer.ServiceProcessedSeq < -1 || offer.ServiceProcessedSeq > LastSeq)
            {
                _state = GateState.Reconciling;
                _lockCode = ErrorCode.ReconcileConflict;
                outcome.Error = Fail(ErrorCode.ReconcileConflict, "service processed seq " + offer.ServiceProcessedSeq + " outside [-1," + LastSeq + "]");
                return false;
            }

            long expectedSim = offer.ServiceProcessedSeq >= 0 ? _journal[(int)offer.ServiceProcessedSeq].SimMs : 0;
            if (offer.ServiceSimMs != expectedSim)
            {
                _state = GateState.Reconciling;
                _lockCode = ErrorCode.ReconcileConflict;
                outcome.Error = Fail(ErrorCode.ReconcileConflict, "service sim time " + offer.ServiceSimMs + " differs from world " + expectedSim);
                return false;
            }

            _state = GateState.Reconciling;
            outcome.Accepted = true;
            outcome.Session = _session;
            outcome.Generation = _generation;
            for (long seq = offer.ServiceProcessedSeq + 1; seq <= LastSeq; seq++)
            {
                if (seq < 0) continue;
                outcome.Replays.Add(MakeReplay(_journal[(int)seq]));
            }
            // A still unacknowledged end result is repeated for comparison even when the service
            // already stored later ticks (lost ACK).
            if (_pendingResult != null && _pendingResult.Seq <= offer.ServiceProcessedSeq)
            {
                outcome.Replays.Add(MakeReplay(_pendingResult));
            }
            for (int i = 0; i < outcome.Replays.Count; i++)
            {
                ContractError replayError;
                if (!ValidateGenerated(outcome.Replays[i], out replayError))
                {
                    outcome.Accepted = false;
                    outcome.Replays.Clear();
                    outcome.Error = replayError;
                    _lockCode = ErrorCode.ReconcileConflict;
                    return false;
                }
            }
            return true;
        }

        public bool ConfirmReconciled(out ContractError error)
        {
            error = default;
            if (_state != GateState.Reconciling) { error = Fail(ErrorCode.InvalidState, "confirm requires Reconciling, was " + _state); return false; }
            if (_lockCode != ErrorCode.None) { error = Fail(_lockCode, "reconciliation is locked"); return false; }
            if (HasUnfinishedOperation)
            {
                error = Fail(ErrorCode.InvalidState, "unfinished accepted operation must be finalized before reconciliation completes");
                return false;
            }

            if (_resumeRequested)
            {
                _paused = false;
                _resumeRequested = false;
            }
            if (_servicePaused)
            {
                _paused = true;
                _servicePaused = false;
            }

            if (_pendingResult != null)
                _state = _paused ? GateState.Paused : GateState.AwaitingAck;
            else
                _state = _paused ? GateState.Paused : GateState.Ready;
            return true;
        }

        private bool FindOpInJournal(string op)
        {
            for (int i = 0; i < _journal.Count; i++)
            {
                if (_journal[i].Op == op && _journal[i].Kind != MessageKind.Tick) return true;
            }
            return false;
        }

        // ------------------------------------------------------------------ decision window

        public bool OpenWindow(CaptureSnapshot snapshot, long remainingMs, out WorldMessage observe, out ContractError error)
        {
            observe = null;
            error = default;
            if (_lockCode != ErrorCode.None)
            {
                error = LockedError("open window is not allowed");
                return false;
            }
            if (_state != GateState.Ready)
            {
                error = Fail(ErrorCode.InvalidState, "open window requires Ready, was " + _state);
                return false;
            }
            if (snapshot == null) { error = Fail(ErrorCode.BadValue, "missing capture snapshot"); return false; }
            if (!MessageParser.IsValidId(snapshot.Frame)) { error = Fail(ErrorCode.BadValue, "invalid frame id"); return false; }
            if (snapshot.PoseSeq < 0) { error = Fail(ErrorCode.BadValue, "invalid pose_seq"); return false; }
            if (snapshot.Seq != LastSeq) { error = Fail(ErrorCode.BadValue, "observe.seq must equal last persisted seq " + LastSeq + ", got " + snapshot.Seq); return false; }
            if (LastSeq < 0) { error = Fail(ErrorCode.BadValue, "line needs a persisted start event before first observe"); return false; }
            if (snapshot.SimMs < _lastSimMs) { error = Fail(ErrorCode.BadValue, "capture sim time precedes last persisted time"); return false; }
            if (remainingMs < ContractLimits.MinRemainingMs || remainingMs > ContractLimits.MaxRemainingMs)
            {
                error = Fail(ErrorCode.BadValue, "remaining_ms out of range");
                return false;
            }
            if (snapshot.ImageWidth < ContractLimits.MinImageSide || snapshot.ImageWidth > ContractLimits.MaxImageSide ||
                snapshot.ImageHeight < ContractLimits.MinImageSide || snapshot.ImageHeight > ContractLimits.MaxImageSide)
            {
                error = Fail(ErrorCode.BadValue, "image size out of range");
                return false;
            }

            _opCounter++;
            string op = _cfg.OpIdFactory != null ? _cfg.OpIdFactory() : "o" + _opCounter;
            if (!MessageParser.IsValidId(op)) { error = Fail(ErrorCode.BadValue, "invalid op id"); return false; }
            if (!_reservedOps.Add(op)) { error = Fail(ErrorCode.BadValue, "op id '" + op + "' was already reserved in this line"); return false; }

            _window = new Window
            {
                Op = op,
                BaseSeq = snapshot.Seq,
                Frame = snapshot.Frame,
                PoseSeq = snapshot.PoseSeq,
                Generation = _generation,
                DeadlineMs = _clock.NowMs + remainingMs,
            };

            observe = new WorldMessage
            {
                Kind = MessageKind.Observe,
                Session = _session,
                World = _cfg.World,
                Revision = _cfg.Revision,
                Line = _cfg.Line,
                Generation = _generation,
                Seq = snapshot.Seq,
                Frame = snapshot.Frame,
                PoseSeq = snapshot.PoseSeq,
                Op = op,
                SimMs = snapshot.SimMs,
                RemainingMs = remainingMs,
                Image = new ImageInfo { Format = "png", Width = snapshot.ImageWidth, Height = snapshot.ImageHeight },
            };
            if (!ValidateGenerated(observe, out error)) return false;
            _state = GateState.AwaitingChoice;
            return true;
        }

        public bool Poll(out WindowClosedInfo closed)
        {
            closed = null;
            if (_state == GateState.AwaitingChoice && _window != null && !_window.ProposalAccepted && _clock.NowMs > _window.DeadlineMs)
            {
                closed = new WindowClosedInfo { Op = _window.Op, Reason = WindowCloseReason.Timeout };
                _window = null;
                _state = GateState.Ready;
                return true;
            }
            return false;
        }

        public ProposalDisposition ReceivePropose(WorldMessage proposal, out ContractError error)
        {
            error = default;
            if (proposal == null || proposal.Kind != MessageKind.Propose)
            {
                error = Fail(ErrorCode.WrongType, "expected a propose message");
                return ProposalDisposition.Rejected;
            }
            if (_state == GateState.Disconnected || _session == null || proposal.Session != _session)
            {
                error = Fail(ErrorCode.StaleSession, "proposal belongs to another or a closed session");
                return ProposalDisposition.Rejected;
            }
            if (proposal.World != _cfg.World || proposal.Revision != _cfg.Revision || proposal.Line != _cfg.Line)
            {
                error = Fail(ErrorCode.BindingMismatch, "proposal binding differs from world");
                return ProposalDisposition.Rejected;
            }
            if (_lockCode != ErrorCode.None)
            {
                error = LockedError("proposal rejected");
                return ProposalDisposition.Rejected;
            }
            if (_state == GateState.Stopped)
            {
                error = Fail(ErrorCode.InvalidState, "session stopped");
                return ProposalDisposition.Rejected;
            }
            if (proposal.Generation != _generation)
            {
                error = Fail(ErrorCode.StaleGeneration, "generation " + proposal.Generation + " != " + _generation);
                return ProposalDisposition.Rejected;
            }
            if (_paused || _state == GateState.Paused)
            {
                error = Fail(ErrorCode.InvalidState, "world is paused");
                return ProposalDisposition.Rejected;
            }
            if (_state == GateState.Disconnected || _state == GateState.Reconciling)
            {
                error = Fail(ErrorCode.InvalidState, "world is " + _state);
                return ProposalDisposition.Rejected;
            }
            if (_window == null)
            {
                error = Fail(ErrorCode.StaleWindow, "no open decision window");
                return ProposalDisposition.Rejected;
            }

            bool sameOp = proposal.Op == _window.Op;
            bool sameBinding = proposal.Frame == _window.Frame && proposal.PoseSeq == _window.PoseSeq && proposal.BaseSeq == _window.BaseSeq;

            if (_window.ProposalAccepted)
            {
                if (sameOp)
                {
                    if (!sameBinding || proposal.Action == null || !proposal.Action.SameAs(_window.AcceptedAction))
                    {
                        EngageLock(ErrorCode.ProtocolConflict);
                        error = Fail(ErrorCode.ProtocolConflict, "same op with different content");
                        return ProposalDisposition.Rejected;
                    }
                    return ProposalDisposition.Duplicate;
                }
                error = Fail(ErrorCode.StaleWindow, "window already executing op " + _window.Op);
                return ProposalDisposition.Rejected;
            }

            // window is AwaitingChoice here (accepted window implies Executing / pending ack / paused / stopped, handled above/after)
            if (_state != GateState.AwaitingChoice)
            {
                error = Fail(ErrorCode.InvalidState, "world is " + _state);
                return ProposalDisposition.Rejected;
            }
            if (_clock.NowMs > _window.DeadlineMs)
            {
                _window = null;
                _state = GateState.Ready;
                error = Fail(ErrorCode.DeadlineExpired, "proposal arrived after window deadline");
                return ProposalDisposition.Rejected;
            }
            if (!sameOp)
            {
                error = Fail(ErrorCode.StaleWindow, "proposal op " + proposal.Op + " is not the open window " + _window.Op);
                return ProposalDisposition.Rejected;
            }
            if (!sameBinding)
            {
                error = Fail(ErrorCode.StaleWindow, "proposal binding differs from the captured frame");
                return ProposalDisposition.Rejected;
            }
            if (proposal.Action == null)
            {
                error = Fail(ErrorCode.BadValue, "proposal has no action");
                return ProposalDisposition.Rejected;
            }

            // Durable op reservation: the accepted operation is committed to the world journal BEFORE
            // the motor may start; a crash/restart can therefore never lose or repeat it silently.
            var accept = new WorldMessage
            {
                Kind = MessageKind.Accept,
                Session = _session,
                World = _cfg.World,
                Revision = _cfg.Revision,
                Line = _cfg.Line,
                Generation = _window.Generation,
                Seq = _journal.Count,
                SimMs = _lastSimMs,
                FromMs = _lastSimMs,
                Op = _window.Op,
                BaseSeq = _window.BaseSeq,
                Frame = _window.Frame,
                PoseSeq = _window.PoseSeq,
                Action = proposal.Action.Clone(),
            };
            if (!ValidateGenerated(accept, out error)) return ProposalDisposition.Rejected;
            if (!AppendPersisted(accept, out error)) return ProposalDisposition.Rejected;

            _window.ProposalAccepted = true;
            _window.AcceptedAction = proposal.Action.Clone();
            _state = GateState.Executing;
            return ProposalDisposition.Accepted;
        }

        public bool CloseWindowWithoutProposal(out ContractError error)
        {
            error = default;
            if (_state != GateState.AwaitingChoice || _window == null)
            {
                error = Fail(ErrorCode.InvalidState, "close requires AwaitingChoice, was " + _state);
                return false;
            }
            _window = null;
            _state = GateState.Ready;
            return true;
        }

        // ------------------------------------------------------------------ world events

        public bool AppendTick(long simMs, out WorldMessage tick, out ContractError error)
        {
            return AppendTick(simMs, 0, null, out tick, out error);
        }

        public bool AppendTick(long simMs, long poseSeq, PoseFact pose, out WorldMessage tick, out ContractError error)
        {
            tick = null;
            error = default;
            if (_lockCode != ErrorCode.None)
            {
                error = LockedError("no simulation time advances while locked");
                return false;
            }
            if (_state != GateState.Ready && _state != GateState.AwaitingChoice &&
                _state != GateState.Executing && _state != GateState.AwaitingAck)
            {
                error = Fail(ErrorCode.InvalidState, "no simulation time advances while " + _state);
                return false;
            }
            if (_journal.Count == 0 && simMs != 0)
            {
                error = Fail(ErrorCode.BadValue, "the first persisted event of a line is the start tick at sim_ms 0");
                return false;
            }
            if (simMs < _lastSimMs)
            {
                error = Fail(ErrorCode.BadValue, "sim_ms must not decrease (" + simMs + " < " + _lastSimMs + ")");
                return false;
            }
            tick = new WorldMessage
            {
                Kind = MessageKind.Tick,
                Session = _session,
                World = _cfg.World,
                Revision = _cfg.Revision,
                Line = _cfg.Line,
                Generation = _generation,
                Seq = _journal.Count,
                SimMs = simMs,
                FromMs = _lastSimMs,
                PoseSeq = poseSeq,
                Pose = pose != null ? pose.Clone() : null,
            };
            if (!ValidateGenerated(tick, out error)) { tick = null; return false; }
            if (!AppendPersisted(tick, out error)) { tick = null; return false; }
            _lastSimMs = simMs;
            return true;
        }

        public bool AppendProgress(CaptureSnapshot pose, Sensed sensed, long simMs, out WorldMessage progress, out ContractError error)
        {
            progress = null;
            error = default;
            if (_lockCode != ErrorCode.None)
            {
                error = LockedError("progress is not allowed while locked");
                return false;
            }
            if (_state != GateState.Executing || _window == null || !_window.ProposalAccepted || _window.Completed)
            {
                error = Fail(ErrorCode.InvalidState, "progress requires an unfinished accepted operation, was " + _state);
                return false;
            }
            if (pose == null) { error = Fail(ErrorCode.BadValue, "missing pose"); return false; }
            if (pose.PoseSeq < 0) { error = Fail(ErrorCode.BadValue, "invalid pose_seq"); return false; }
            if (simMs < _lastSimMs) { error = Fail(ErrorCode.BadValue, "sim_ms must not decrease"); return false; }
            progress = new WorldMessage
            {
                Kind = MessageKind.Progress,
                Session = _session,
                World = _cfg.World,
                Revision = _cfg.Revision,
                Line = _cfg.Line,
                Generation = _window.Generation,
                Frame = _window.Frame,
                Op = _window.Op,
                Seq = _journal.Count,
                SimMs = simMs,
                FromMs = _lastSimMs,
                PoseSeq = pose.PoseSeq,
                Sensed = sensed != null ? sensed.Clone() : new Sensed(),
            };
            if (!ValidateGenerated(progress, out error)) { progress = null; return false; }
            if (!AppendPersisted(progress, out error)) { progress = null; return false; }
            _lastSimMs = simMs;
            return true;
        }

        public bool CompleteOperation(string status, Sensed sensed, long simMs, long poseSeq, out WorldMessage result, out ContractError error)
        {
            return CompleteOperation(status, sensed, simMs, poseSeq, null, out result, out error);
        }

        /// <summary>Completes an accepted operation; pose carries the physical facts measured with the result (persisted atomically with it).</summary>
        public bool CompleteOperation(string status, Sensed sensed, long simMs, long poseSeq, PoseFact pose, out WorldMessage result, out ContractError error)
        {
            result = null;
            error = default;
            if (!HasUnfinishedOperation)
            {
                error = Fail(ErrorCode.InvalidState, "no unfinished accepted operation to complete");
                return false;
            }
            if (_state != GateState.Executing && _state != GateState.Paused && _state != GateState.Stopped &&
                _state != GateState.Reconciling && _state != GateState.Locked)
            {
                error = Fail(ErrorCode.InvalidState, "cannot complete while " + _state);
                return false;
            }
            if (Array.IndexOf(MessageParser.Statuses, status) < 0)
            {
                error = Fail(ErrorCode.BadValue, "unknown status '" + status + "'");
                return false;
            }
            if (simMs < _lastSimMs || poseSeq < 0)
            {
                error = Fail(ErrorCode.BadValue, "invalid completion time or pose");
                return false;
            }
            result = new WorldMessage
            {
                Kind = MessageKind.Result,
                Session = _session,
                World = _cfg.World,
                Revision = _cfg.Revision,
                Line = _cfg.Line,
                Generation = _window.Generation,
                Frame = _window.Frame,
                Op = _window.Op,
                Seq = _journal.Count,
                Status = status,
                SimMs = simMs,
                Sensed = sensed != null ? sensed.Clone() : new Sensed(),
                Pose = pose != null ? pose.Clone() : null,
                PoseSeq = poseSeq,
                BaseSeq = _window.BaseSeq,
                FromMs = _lastSimMs,
            };
            if (!ValidateGenerated(result, out error)) { result = null; return false; }
            if (!AppendPersisted(result, out error)) { result = null; return false; }
            _lastSimMs = simMs;
            _pendingResult = result.Clone();
            _window.Completed = true;
            // A storage lock is cleared by the successful retry itself; conflict locks stay.
            if (_lockCode == ErrorCode.StorageFailed) _lockCode = ErrorCode.None;
            if (_state == GateState.Executing) _state = GateState.AwaitingAck;
            else if (_state == GateState.Locked && _lockCode == ErrorCode.None) _state = GateState.AwaitingAck;
            return true;
        }

        // ------------------------------------------------------------------ ack

        public bool ReceiveAck(WorldMessage ack, out ContractError error)
        {
            error = default;
            if (ack == null || ack.Kind != MessageKind.Ack)
            {
                error = Fail(ErrorCode.WrongType, "expected an ack message");
                return false;
            }
            if (_state == GateState.Disconnected || _session == null || ack.Session != _session)
            {
                error = Fail(ErrorCode.StaleSession, "ack belongs to another or a closed session");
                return false;
            }
            if (ack.World != _cfg.World || ack.Revision != _cfg.Revision || ack.Line != _cfg.Line)
            {
                error = Fail(ErrorCode.BindingMismatch, "ack binding differs from world");
                return false;
            }
            if (_state == GateState.Reconciling)
            {
                error = Fail(ErrorCode.InvalidState, "ack during reconciliation is not allowed");
                return false;
            }
            if (ack.Generation != _generation)
            {
                error = Fail(ErrorCode.StaleGeneration, "ack generation " + ack.Generation + " != " + _generation);
                return false;
            }
            if (_pendingResult == null)
            {
                error = Fail(ErrorCode.NoPendingAck, "no pending result");
                return false;
            }
            if (ack.Op != _pendingResult.Op || ack.Seq != _pendingResult.Seq)
            {
                error = Fail(ErrorCode.NoPendingAck, "ack does not match pending result");
                return false;
            }
            _pendingResult = null;
            _window = null;
            if (_state == GateState.AwaitingAck)
                _state = _paused ? GateState.Paused : GateState.Ready;
            return true;
        }

        // ------------------------------------------------------------------ reconcile

        public bool HandleReconcile(WorldMessage reconcile, out List<WorldMessage> replays, out ContractError error)
        {
            replays = null;
            error = default;
            if (reconcile == null || reconcile.Kind != MessageKind.Reconcile)
            {
                error = Fail(ErrorCode.WrongType, "expected a reconcile message");
                return false;
            }
            if (_state == GateState.Disconnected || _session == null || reconcile.Session != _session)
            {
                error = Fail(ErrorCode.StaleSession, "reconcile belongs to another session");
                return false;
            }
            if (reconcile.World != _cfg.World || reconcile.Revision != _cfg.Revision || reconcile.Line != _cfg.Line)
            {
                error = Fail(ErrorCode.BindingMismatch, "reconcile binding differs from world");
                return false;
            }
            if (reconcile.Generation != _generation)
            {
                error = Fail(ErrorCode.StaleGeneration, "reconcile generation " + reconcile.Generation + " != " + _generation);
                return false;
            }
            if (_lockCode != ErrorCode.None)
            {
                error = LockedError("reconcile is not allowed while locked");
                return false;
            }
            if (reconcile.AfterSeq > LastSeq)
            {
                EngageLock(ErrorCode.ReconcileConflict);
                error = Fail(ErrorCode.ReconcileConflict, "after_seq " + reconcile.AfterSeq + " is ahead of world " + LastSeq);
                return false;
            }

            var list = new List<WorldMessage>();
            for (long seq = reconcile.AfterSeq + 1; seq <= LastSeq; seq++)
                list.Add(MakeReplay(_journal[(int)seq]));
            // Lost ACK: repeat the still open end result for comparison even if later records exist.
            if (_pendingResult != null && _pendingResult.Seq <= reconcile.AfterSeq)
                list.Add(MakeReplay(_pendingResult));
            for (int i = 0; i < list.Count; i++)
            {
                if (!ValidateGenerated(list[i], out error)) return false;
            }
            replays = list;
            return true;
        }

        // ------------------------------------------------------------------ pause / resume / stop / disconnect

        public bool Pause(out ContractError error)
        {
            error = default;
            if (_state == GateState.Disconnected || _state == GateState.Stopped || _state == GateState.Paused ||
                _state == GateState.Reconciling || _state == GateState.Locked || _lockCode != ErrorCode.None)
            {
                error = Fail(ErrorCode.InvalidState, "cannot pause while " + _state);
                return false;
            }
            if (_window != null && !_window.ProposalAccepted)
                _window = null; // open choice window is void; op stays consumed
            _paused = true;
            _resumeRequested = false;
            _generation++;
            _state = GateState.Paused;
            return true;
        }

        public bool Resume(out ContractError error)
        {
            error = default;
            if (_state != GateState.Paused)
            {
                error = Fail(ErrorCode.InvalidState, "resume requires Paused, was " + _state);
                return false;
            }
            _resumeRequested = true;
            _generation++;
            _state = GateState.Reconciling;
            return true;
        }

        public bool Stop(out ContractError error)
        {
            error = default;
            if (_state == GateState.Disconnected || _state == GateState.Stopped)
            {
                error = Fail(ErrorCode.InvalidState, "cannot stop while " + _state);
                return false;
            }
            if (_window != null && !_window.ProposalAccepted)
                _window = null;
            _paused = false;
            _resumeRequested = false;
            _generation++;
            _state = GateState.Stopped;
            return true;
        }

        public bool Restart(out ContractError error)
        {
            error = default;
            if (_state != GateState.Stopped)
            {
                error = Fail(ErrorCode.InvalidState, "restart requires Stopped, was " + _state);
                return false;
            }
            _session = null;
            _generation = 0;
            _paused = false;
            _resumeRequested = false;
            _lockCode = ErrorCode.None;
            _servicePaused = false;
            _state = GateState.Disconnected;
            return true;
        }

        public bool AuthorizeResumeWhileDisconnected(out ContractError error)
        {
            error = default;
            if (_state != GateState.Disconnected || HasUnfinishedOperation || _lockCode != ErrorCode.None)
            {
                error = Fail(ErrorCode.InvalidState, "cannot authorize resume before a safe disconnected state");
                return false;
            }
            _paused = false;
            return true;
        }

        public bool Disconnect(out ContractError error)
        {
            error = default;
            if (_state == GateState.Stopped)
            {
                error = Fail(ErrorCode.InvalidState, "stopped session cannot disconnect; restart instead");
                return false;
            }
            if (_state == GateState.Disconnected) return true;
            if (_window != null && !_window.ProposalAccepted)
                _window = null; // pending choice dies with the session
            _session = null;
            _state = GateState.Disconnected;
            return true;
        }

        // ------------------------------------------------------------------ helpers

        private string NextSessionId()
        {
            _sessionCounter++;
            if (_cfg.SessionIdFactory != null) return _cfg.SessionIdFactory();
            var bytes = new byte[6];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
            return "s" + BitConverter.ToString(bytes).Replace("-", string.Empty).ToLowerInvariant();
        }

        private WorldMessage MakeReplay(WorldMessage record)
        {
            return new WorldMessage
            {
                Kind = MessageKind.Replay,
                Session = _session,
                World = _cfg.World,
                Revision = _cfg.Revision,
                Line = _cfg.Line,
                Generation = _generation,
                Record = record.Clone(),
            };
        }
    }
}
