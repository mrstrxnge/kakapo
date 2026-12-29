using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using Alpha.Contract;

namespace Alpha.Runtime
{
    /// <summary>Monotonic milliseconds for the gate's local deadlines.</summary>
    public sealed class MonoClock : IGateClock
    {
        public long NowMs => (long)(Time.realtimeSinceStartupAsDouble * 1000.0);
    }

    /// <summary>
    /// WorldLink — the one regular execution path of Kakapo (work order 29.12.2026):
    /// proposal source (test driver, later the model adapter) -> WorldGate -> durable accept
    /// reservation -> body motor -> measured pose -> durable result+pose -> Python service -> ACK.
    /// It owns the durable world journal (FileWorldJournal), the gate, the loopback channel to the
    /// deterministic life service and the decision-window loop. While the link is not Ready the
    /// simulation stands still (the observer stays usable). A link loss finalizes a running op
    /// honestly from the body's measured outcome, never repeats it; an open op restored from the
    /// journal after a crash stays locked (ConfirmReconciled refuses, no fabricated result).
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class WorldLink : MonoBehaviour
    {
        public enum LinkState { Off, NoService, Handshaking, Ready, Blocked, LinkLost }

        public bool Active;
        public WorldController World;
        public BodyController Body;
        public EyeSensor Eyes;
        public BodyRig Rig;
        public string RunDirectory;
        public string Revision = "r1";
        public bool RequireInteractionAdapter;
        public long WindowMs = 8000;
        public float ReconnectInterval = 0.5f;
        /// <summary>Isolated test mode: synthetic proposals (T) are allowed through the same gate path.</summary>
        public bool IsolatedTestMode;

        public LinkState State { get; private set; } = LinkState.Off;
        public string LastStatus { get; private set; } = "aus";
        public string LastError { get; private set; }
        public WorldGate Gate => _gate;
        public FileWorldJournal Journal => _journal;
        public MonoClock Clock => _clock;
        public bool AllowSynthetic => IsolatedTestMode && _syntheticOnly;
        public int BadInboundFrames { get; private set; }
        public int ProtocolErrors { get; private set; }
        public int AcceptedOps { get; private set; }
        public int CompletedOps { get; private set; }
        public int AckedOps { get; private set; }
        public int SyntheticProposals { get; private set; }
        public int ServiceProposals { get; private set; }
        public int WindowsOpened { get; private set; }
        public string LastProposalSource { get; private set; } = "—";
        public bool OpRunning => _opRunning;
        public bool CanStep => Active && State == LinkState.Ready && _ch.Connected &&
            _gate != null && !_gate.Blocked && !_manualPause && !_stopRequested && !_needsExplicitResume &&
            (_gate.State == GateState.Ready || _gate.State == GateState.AwaitingChoice ||
             _gate.State == GateState.Executing || _gate.State == GateState.AwaitingAck);

        private readonly LoopbackChannel _ch = new LoopbackChannel();
        private MonoClock _clock;
        private WorldGate _gate;
        private FileWorldJournal _journal;
        private bool _bound;
        private float _nextConnect;
        private bool _awaitingFrame;
        private string _frameId;
        private WorldMessage _windowObserve;
        private bool _windowAnswered;
        private bool _opRunning;
        private long _lastTickStep = -1;
        private bool _subscribed;
        private float _handshakeDeadline;
        private float _nextAckRetry;
        private bool _syncSent;
        private bool _manualPause;
        private bool _stopRequested;
        private bool _needsExplicitResume;
        private bool _syntheticOnly;
        private string _captureSession;
        private long _captureGeneration;
        private float _captureDeadline;
        private PoseSample _windowPose;

        public static string RunDirFromArgs()
        {
            string[] args = Environment.GetCommandLineArgs();
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (args[i] == "-kakapoRunDir") return args[i + 1];
            }
            return null;
        }

        private void OnEnable()
        {
            if (World != null) Subscribe();
        }

        // The serialized scene is loaded directly by the Player; SmallRoom.Build is
        // an Editor/test factory, not a runtime entry point. Apply launch arguments here.
        private void Start()
        {
            string explicitRun = RunDirFromArgs();
            if (!string.IsNullOrEmpty(explicitRun))
            {
                RunDirectory = explicitRun;
                Active = true;
                IsolatedTestMode = true;
            }
            Subscribe();
            ConfigureAudit();
        }

        private void Subscribe()
        {
            if (_subscribed || World == null) return;
            World.Link = this;
            World.StepCompleted += OnStepCompleted;
            _subscribed = true;
        }

        private void OnDestroy()
        {
            if (_subscribed && World != null) World.StepCompleted -= OnStepCompleted;
            _subscribed = false;
            _ch.Dispose();
            if (_journal != null)
            {
                _journal.Close();
                _journal = null;
            }
        }

        private void Block(string reason)
        {
            LastError = reason;
            Debug.LogWarning("WORLD_LINK_BLOCKED: " + reason);
            State = LinkState.Blocked;
            AuditState("blocked");
            LastStatus = "GESPERRT";
            InvalidateObservation();
            if (World != null && World.Running) World.PauseLocal();
            _ch.Disconnect();
        }

        private void Update()
        {
            if (!Active || World == null) return;
            Subscribe();
            if (_stopRequested || _manualPause) return;
            if (string.IsNullOrEmpty(RunDirectory)) RunDirectory = Path.Combine(Application.persistentDataPath, "run");
            if (World.Running && State != LinkState.Ready) World.PauseLocal();
            if (State == LinkState.Off) State = LinkState.NoService;

            if (State == LinkState.Handshaking || State == LinkState.Ready)
            {
                if (!_ch.Connected) OnLinkLost();
                else if (State == LinkState.Handshaking && Time.unscaledTime > _handshakeDeadline)
                    OnLinkLost();
            }
            if (State == LinkState.NoService || State == LinkState.LinkLost) TickReconnect();

            string line;
            while (_ch.Connected && (State == LinkState.Handshaking || State == LinkState.Ready) && _ch.TryDequeue(out line))
            {
                HandleLine(line);
            }
            if (State != LinkState.Ready || _gate == null) return;
            PollAuditResume();
            if (!_ch.Connected) { OnLinkLost(); return; }
            if (_gate.Blocked) { Block("Gate: gesperrt"); return; }
            if (_gate.HasPendingResult && Time.unscaledTime >= _nextAckRetry)
            {
                _nextAckRetry = Time.unscaledTime + 1f;
                SendReplay(_gate.PendingResult);
            }

            if (_gate.State == GateState.AwaitingChoice)
            {
                WindowClosedInfo closed;
                if (_gate.Poll(out closed))
                {
                    _windowObserve = null;
                    _windowAnswered = false;
                }
            }

            // Open the next decision window: capture a fresh eye frame, then observe.
            if (_gate.State == GateState.Ready && World.Running && !_awaitingFrame)
            {
                string fid, ferr;
                if (Eyes.TryRequest(_gate.LastSeq, out fid, out ferr))
                {
                    _awaitingFrame = true;
                    _frameId = fid;
                    _captureSession = _gate.Session;
                    _captureGeneration = _gate.Generation;
                    _captureDeadline = Time.unscaledTime + 5f;
                }
            }
            if (_awaitingFrame)
            {
                if (Time.unscaledTime > _captureDeadline) { Block("Augenaufnahme abgelaufen"); return; }
                EyeSensor.CapturedFrame frame;
                if (Eyes.TryGetReady(_frameId, out frame))
                {
                    _awaitingFrame = false;
                    _frameId = null;
                    // A late frame is dropped, never relabelled: it may only open a window while
                    // the world is still Ready and running and the frame itself is valid.
                    if (State == LinkState.Ready && _gate.State == GateState.Ready && World.Running && frame != null && frame.Ok &&
                        _captureSession == _gate.Session && _captureGeneration == _gate.Generation && frame.Seq == _gate.LastSeq)
                    {
                        var snap = new CaptureSnapshot { Frame = frame.FrameId, PoseSeq = frame.PoseSeq, Seq = frame.Seq, SimMs = frame.SimMs,
                            ImageWidth = frame.Width, ImageHeight = frame.Height };
                        WorldMessage observe;
                        ContractError oerr;
                        if (_gate.OpenWindow(snap, WindowMs, out observe, out oerr))
                        {
                            _windowObserve = observe;
                            _windowPose = frame.Pose;
                            _windowAnswered = false;
                            WindowsOpened++;
                            if (!_ch.SendObservation(observe, frame.Png))
                            {
                                // No accept/motor reservation exists yet. A peer lost
                                // during image transport is recoverable by a fresh
                                // session, never by replaying the old image or action.
                                if (!_ch.Connected) OnLinkLost();
                                else Block("Sensorbild nicht übertragen: " + _ch.LastError);
                                return;
                            }
                        }
                    }
                }
            }

            // A pause voids an unanswered choice window (no late action after a pause).
            if (World.Paused && _gate.State == GateState.AwaitingChoice)
            {
                ContractError cerr;
                if (_gate.CloseWindowWithoutProposal(out cerr))
                {
                    _windowObserve = null;
                    _windowAnswered = false;
                }
                _awaitingFrame = false;
                _frameId = null;
            }

            UpdateOpExecution();
        }

        // ------------------------------------------------------------------ transport / handshake

        private void TickReconnect()
        {
            if (_manualPause || _stopRequested || State == LinkState.Handshaking || State == LinkState.Ready || State == LinkState.Blocked) return;
            if (Time.unscaledTime < _nextConnect) return;
            _nextConnect = Time.unscaledTime + ReconnectInterval;
            string infoPath = Path.Combine(RunDirectory, "service.json");
            if (!File.Exists(infoPath))
            {
                State = LinkState.NoService;
                LastStatus = "kein Dienst (service.json fehlt)";
                return;
            }
            int port;
            string token, profileKey, serr;
            bool syntheticOnly;
            if (!TryReadServiceInfo(infoPath, out port, out token, out profileKey, out syntheticOnly, out serr))
            {
                State = LinkState.NoService;
                LastStatus = "service.json unlesbar: " + serr;
                return;
            }
            _syntheticOnly = syntheticOnly;
            if (!_bound)
            {
                if (!Bind(profileKey, out serr))
                {
                    Block("journal/bind: " + serr);
                    return;
                }
            }
            if (!_ch.Connect("127.0.0.1", port, 500))
            {
                State = LinkState.NoService;
                LastStatus = "kein Dienst (" + _ch.LastError + ")";
                return;
            }
            State = LinkState.Handshaking;
            _syncSent = false;
            _handshakeDeadline = Time.unscaledTime + 15f;
            LastStatus = "verbinde …";
            SendCtl("auth", "\"token\":" + JsonOut.Str(token) + ",\"wire_version\":" + JsonOut.Int(LoopbackChannel.WireVersion));
        }

        private bool Bind(string profileKey, out string error)
        {
            error = null;
            try
            {
                _clock = new MonoClock();
                if (RequireInteractionAdapter && (Body == null || Body.Interaction == null))
                    throw new InvalidOperationException("scene requires a world interaction adapter");
                string journalPath = Path.Combine(RunDirectory, FileWorldJournal.FileName);
                string bindingPath = Path.Combine(RunDirectory, "world.binding.json");
                bool existing = File.Exists(journalPath);
                string binding = "{\"profile\":" + JsonOut.Str(profileKey) + ",\"world\":" + JsonOut.Str(World.WorldId) +
                    ",\"revision\":" + JsonOut.Str(Revision) + ",\"line\":" + JsonOut.Str(World.LineId) + "}";
                if (File.Exists(bindingPath) != existing || (existing && File.ReadAllText(bindingPath) != binding))
                {
                    error = "world binding is absent or differs from profile/revision/line; refusing to reset";
                    return false;
                }
                FileWorldJournal opened;
                if (!FileWorldJournal.Open(journalPath, !existing, out opened, out error)) return false;
                _journal = opened;
                if (!existing)
                {
                    byte[] bytes = System.Text.Encoding.UTF8.GetBytes(binding);
                    using (var fs = new FileStream(bindingPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        fs.Write(bytes, 0, bytes.Length);
                        fs.Flush(true);
                    }
                }
                List<WorldMessage> records = new List<WorldMessage>(opened.LoadedRecords);
                if (Body.Interaction != null && Body.Interaction.WorldRevision != Revision)
                    throw new InvalidOperationException("interaction adapter/world revision mismatch");
                var cfg = new GateConfig
                {
                    World = World.WorldId,
                    Revision = Revision,
                    Line = World.LineId,
                    ProfileKey = profileKey,
                    ChoiceBudgetMs = WindowMs,
                    Sink = _journal,
                    OpIdFactory = () => "o" + Guid.NewGuid().ToString("N").Substring(0, 10),
                };
                _gate = new WorldGate(cfg, _clock);
                if (records.Count > 0)
                {
                    ContractError rerr;
                    if (!_gate.Restore(records, out rerr))
                    {
                        _journal.Close();
                        _journal = null;
                        _gate = null;
                        error = "restore refused: " + rerr;
                        return false;
                    }
                    // Restore the actual last durable state before the link can make observations.
                    // Unfinished reservations remain blocked; never infer or replay a physical effect.
                    if (_gate.UnfinishedOp == null && !World.RestoreLinkedState(records[records.Count - 1], out error))
                    {
                        _journal.Close();
                        _journal = null;
                        return false;
                    }
                    _needsExplicitResume = true; // restored process never starts acting automatically
                }
                if (_gate.UnfinishedOp == null && Body.Interaction != null &&
                    !Body.Interaction.TryRestore(records, out error))
                    throw new InvalidOperationException("interaction restore: " + error);
                _bound = true;
                Subscribe();
                return true;
            }
            catch (Exception ex)
            {
                if (_journal != null) { _journal.Close(); _journal = null; }
                error = ex.Message;
                return false;
            }
        }

        private static bool TryReadServiceInfo(string path, out int port, out string token, out string profileKey, out bool syntheticOnly, out string error)
        {
            port = 0; token = null; profileKey = null; syntheticOnly = false; error = null;
            try
            {
                JsonValue root;
                ContractError perr;
                if (!StrictJson.TryParse(File.ReadAllText(path), out root, out perr))
                {
                    error = "json: " + perr;
                    return false;
                }
                var o = root as JsonObject;
                if (o == null) { error = "not an object"; return false; }
                JsonValue v;
                if (IntOf(o, "wire_version", -1) != LoopbackChannel.WireVersion) { error = "incompatible wire version"; return false; }
                if (!o.TryGet("port", out v) || !(v is JsonNumber)) { error = "port missing"; return false; }
                long portValue = IntOf(o, "port", -1);
                if (portValue < 1 || portValue > 65535) { error = "invalid port"; return false; }
                port = (int)portValue;
                if (!o.TryGet("token", out v) || !(v is JsonString)) { error = "token missing"; return false; }
                token = ((JsonString)v).Value;
                if (!o.TryGet("profile_key", out v) || !(v is JsonString)) { error = "profile_key missing"; return false; }
                profileKey = ((JsonString)v).Value;
                syntheticOnly = StrOf(o, "proposal_mode") == "synthetic";
                return port > 0 && port < 65536 && MessageParser.IsValidId(profileKey) &&
                    token.Length >= 16 && token.Length <= 256;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        private void OnLinkLost()
        {
            _ch.Disconnect();
            State = LinkState.LinkLost;
            LastStatus = "Verbindung weg – Simulation steht";
            if (_gate == null) return;
            if (_gate.State == GateState.AwaitingChoice)
            {
                ContractError cerr;
                if (_gate.CloseWindowWithoutProposal(out cerr))
                {
                    _windowObserve = null;
                    _windowAnswered = false;
                }
            }
            InvalidateObservation();
            if (World.Running) World.PauseLocal();          // interrupts a running command with a real outcome
            UpdateOpExecution();                       // finalize honestly from the measured outcome
            ContractError derr;
            _gate.Disconnect(out derr);
            if (_gate.Blocked) { Block("Abgleich nach Fehler gesperrt"); return; }
            _nextConnect = Time.unscaledTime + ReconnectInterval;
        }

        private void SendCtl(string ctl, string extra = null)
        {
            if (!_ch.Send("{\"ctl\":" + JsonOut.Str(ctl) + (string.IsNullOrEmpty(extra) ? "" : "," + extra) + "}"))
                _ch.Disconnect();
        }

        private void SendWorld(WorldMessage message)
        {
            if (!_ch.Send(MessageWriter.ToJson(message))) _ch.Disconnect();
        }

        private void SendReplay(WorldMessage record)
        {
            if (record == null) return;
            var replay = new WorldMessage
            {
                Kind = MessageKind.Replay,
                Session = _gate.Session,
                World = _gate.Config.World,
                Revision = _gate.Config.Revision,
                Line = _gate.Config.Line,
                Generation = _gate.Generation,
                Record = record.Clone(),
            };
            SendWorld(replay);
        }

        private void HandleLine(string line)
        {
            JsonValue root;
            ContractError jerr;
            if (!StrictJson.TryParse(line, out root, out jerr))
            {
                BadInboundFrames++;
                return;
            }
            var o = root as JsonObject;
            if (o == null)
            {
                BadInboundFrames++;
                return;
            }
            JsonValue cv;
            if (o.TryGet("ctl", out cv))
            {
                var cs = cv as JsonString;
                if (cs == null) { BadInboundFrames++; return; }
                HandleCtl(cs.Value, o);
                return;
            }
            WorldMessage msg;
            ContractError perr;
            if (!MessageParser.TryParse(line, out msg, out perr))
            {
                BadInboundFrames++;
                return;
            }
            if (_gate == null) return;
            switch (msg.Kind)
            {
                case MessageKind.Propose:
                    if (State != LinkState.Ready) return;
                    _windowAnswered = true;
                    HandlePropose(msg, false);
                    break;
                case MessageKind.Ack:
                    {
                        ContractError aerr;
                        if (_gate.ReceiveAck(msg, out aerr)) AckedOps++;
                        else ProtocolErrors++;
                    }
                    break;
                case MessageKind.Reconcile:
                    {
                        List<WorldMessage> replays;
                        ContractError rerr;
                        if (_gate.HandleReconcile(msg, out replays, out rerr))
                        {
                            for (int i = 0; i < replays.Count; i++) SendWorld(replays[i]);
                        }
                        else ProtocolErrors++;
                    }
                    break;
                default:
                    BadInboundFrames++;
                    break;
            }
        }

        private void HandleCtl(string ctl, JsonObject frame)
        {
            if (ctl == "hello")
            {
                JsonValue ov;
                var offerObj = frame.TryGet("offer", out ov) ? ov as JsonObject : null;
                if (!HasKeys(frame, "ctl", "offer", "wire_version") || IntOf(frame, "wire_version", -1) != LoopbackChannel.WireVersion || offerObj == null)
                { Block("Inkompatibler oder unvollständiger Handshake"); return; }
                HandleHello(offerObj);
            }
            else if (ctl == "synced")
            {
                HandleSynced(frame);
            }
            else if (ctl == "error")
            {
                JsonValue ev;
                string err = frame.TryGet("error", out ev) && ev is JsonString ? ((JsonString)ev).Value : "service error";
                ProtocolErrors++;
                LastError = err;
                Block("Dienst: " + err);
            }
        }

        private void HandleHello(JsonObject offerObj)
        {
            if (_gate == null || State != LinkState.Handshaking || _syncSent) return;
            if (_gate.State != GateState.Disconnected)
            {
                ProtocolErrors++;
                return;
            }
            JsonValue paused;
            if (!HasKeys(offerObj, "version", "world", "revision", "line", "profile_key", "processed_seq", "sim_ms", "open_op", "paused") ||
                IntOf(offerObj, "version", -1) != MessageParser.Version || !ValidNullableId(offerObj, "open_op") ||
                !offerObj.TryGet("paused", out paused) || !(paused is JsonBool))
            { Block("Ungültiges Handshake-Angebot"); return; }
            var offer = new HandshakeOffer
            {
                Version = (int)IntOf(offerObj, "version", 0),
                World = StrOf(offerObj, "world"),
                Revision = StrOf(offerObj, "revision"),
                Line = StrOf(offerObj, "line"),
                ProfileKey = StrOf(offerObj, "profile_key"),
                ServiceProcessedSeq = IntOf(offerObj, "processed_seq", -2),
                ServiceSimMs = IntOf(offerObj, "sim_ms", -1),
                ServiceOpenOp = NullableStrOf(offerObj, "open_op"),
                ServicePaused = BoolOf(offerObj, "paused", false),
            };
            ConnectOutcome outcome;
            bool ok = _gate.Connect(offer, out outcome);
            if (!ok || !outcome.Accepted)
            {
                string why = ok ? "rejected" : (outcome.Error.HasValue ? outcome.Error.Value.Code + ": " + outcome.Error.Value.Detail : "rejected");
                SendCtl("blocked", "\"error\":" + JsonOut.Str(why));
                Block("Handshake: " + why);
                return;
            }
            SendCtl("begin", BindingFields());
            // Verify the complete prefix; equality of seq/time/open-op alone cannot prove
            // that a service's prior history has the same content. Duplicate durable events
            // are idempotent and any differing content locks the receiver.
            var all = _gate.Journal;
            for (int i = 0; i < all.Count && _ch.Connected; i++) SendReplay(all[i]);
            _syncSent = true;
            SendCtl("sync", BindingFields() + ",\"processed_seq\":" + JsonOut.Int(_gate.LastSeq) +
                ",\"sim_ms\":" + JsonOut.Int(_gate.LastSimMs) + ",\"open_op\":" +
                (_gate.UnfinishedOp == null ? "null" : JsonOut.Str(_gate.UnfinishedOp)));
        }

        private string BindingFields()
        {
            return "\"session\":" + JsonOut.Str(_gate.Session) + ",\"generation\":" + JsonOut.Int(_gate.Generation);
        }

        private void HandleSynced(JsonObject message)
        {
            if (State != LinkState.Handshaking || !_syncSent || _gate == null ||
                !HasKeys(message, "ctl", "session", "generation", "processed_seq", "sim_ms", "open_op") ||
                !ValidNullableId(message, "open_op") || StrOf(message, "session") != _gate.Session || IntOf(message, "generation", -1) != _gate.Generation ||
                IntOf(message, "processed_seq", -2) != _gate.LastSeq || IntOf(message, "sim_ms", -1) != _gate.LastSimMs ||
                NullableStrOf(message, "open_op") != _gate.UnfinishedOp)
            {
                Block("Dienst hat den persistenten Stand nicht bestätigt");
                return;
            }
            ContractError cerr;
            if (!_gate.ConfirmReconciled(out cerr))
            {
                SendCtl("blocked", "\"error\":" + JsonOut.Str(cerr.ToString()));
                Block("Abgleich gesperrt: " + cerr);
                return;
            }
            if (_gate.LastSeq < 0)
            {
                WorldMessage startTick;
                ContractError terr = default;
                // LastPose is not serialized. Measure the actual freshly loaded scene
                // before committing the initial tick (never for a restored journal).
                if (Rig != null && Rig.LastPose == null) Rig.Measure(0);
                if (Rig == null || Rig.LastPose == null || !_gate.AppendTick(0, Rig.LastPose.PoseSeq, PoseOf(Rig.LastPose), out startTick, out terr))
                {
                    Block("Start-Tick nicht gespeichert: " + terr);
                    return;
                }
                SendCtl("ready", BindingFields());
                SendReplay(startTick);
            }
            else
            {
                SendCtl("ready", BindingFields());
            }
            if (!_ch.Connected) { OnLinkLost(); return; }
            State = LinkState.Ready;
            LastStatus = "verbunden";
            LastError = null;
            _nextAckRetry = 0f;
            if (_gate.IsPaused || _needsExplicitResume) { AuditState("restored-paused"); return; }
            if (!World.Started) World.StartLocal();
            else if (World.Paused && !World.Stopped) World.ResumeLocal();
        }

        // ------------------------------------------------------------------ decision / execution

        private void HandlePropose(WorldMessage proposal, bool synthetic)
        {
            if (State != LinkState.Ready || !World.Running || !_ch.Connected || _gate.Blocked)
                return;
            if (_gate.State == GateState.AwaitingChoice && !SamePhysicalPose(_windowPose, Rig != null ? Rig.LastPose : null))
            {
                ContractError closed;
                _gate.CloseWindowWithoutProposal(out closed);
                InvalidateObservation();
                return;
            }
            ContractError err;
            ProposalDisposition disp = _gate.ReceivePropose(proposal, out err);
            if (disp == ProposalDisposition.Accepted)
            {
                AcceptedOps++;
                _windowObserve = null;
                if (synthetic) { SyntheticProposals++; LastProposalSource = "TESTTREIBER (synthetisch)"; }
                else { ServiceProposals++; LastProposalSource = "Dienst"; }
                // the gate persisted the accept reservation before returning Accepted: forward it now
                SendReplay(_gate.LastRecord);
                if (!_ch.Connected)
                {
                    Block("Accept gespeichert, Verbindungsabbruch vor Motorstart");
                    return;
                }
                AuditBoundary("before-motor", proposal.Action.Kind == "interagieren");
                BodyCommand cmd = ToCommand(proposal.Action);
                string berr;
                if (cmd.Kind != BodyCommandKind.None && Body.TryStart(cmd, out berr))
                {
                    _opRunning = true;
                }
                else
                {
                    // the motor could not start: no motion happened, report that honestly
                    FinishOp(new CommandOutcome { Kind = BodyCommandKind.None, Status = "no_effect" });
                }
            }
            else if (disp == ProposalDisposition.Rejected)
            {
                ProtocolErrors++;
                if (_gate.Blocked) Block("Vorschlag abgewiesen: " + err);
            }
        }

        /// <summary>Test driver entry: a clearly synthetic proposal goes through the same gate path as the service.</summary>
        public bool InjectSyntheticAction(ActionSpec action, out string error)
        {
            error = null;
            if (!AllowSynthetic) { error = "synthetische Vorschläge nur im isolierten Testmodus"; return false; }
            if (State != LinkState.Ready || _gate == null || !World.Running || !_ch.Connected || _gate.Blocked) { error = "Link nicht bereit"; return false; }
            if (_gate.State != GateState.AwaitingChoice || _windowObserve == null || _windowAnswered)
            {
                error = "kein offenes Fenster";
                return false;
            }
            WorldMessage obs = _windowObserve;
            var proposal = new WorldMessage
            {
                Kind = MessageKind.Propose,
                Session = obs.Session,
                World = obs.World,
                Revision = obs.Revision,
                Line = obs.Line,
                Generation = obs.Generation,
                Frame = obs.Frame,
                PoseSeq = obs.PoseSeq,
                Op = obs.Op,
                BaseSeq = obs.Seq,
                Action = action.Clone(),
            };
            _windowAnswered = true;
            int before = AcceptedOps;
            HandlePropose(proposal, true);
            if (AcceptedOps == before) { error = "Vorschlag abgelehnt"; return false; }
            return true;
        }

        private static BodyCommand ToCommand(ActionSpec action)
        {
            if (action == null) return default(BodyCommand);
            switch (action.Kind)
            {
                case "schauen": return BodyCommand.Glance((float)action.YawDeg, (float)action.PitchDeg);
                case "drehen": return BodyCommand.Turn((float)action.Degrees);
                case "gehen": return BodyCommand.Go((float)action.DistanceM);
                case "interagieren": return BodyCommand.Interact();
                default: return default(BodyCommand);
            }
        }

        private void OnStepCompleted()
        {
            if (State != LinkState.Ready || _gate == null) return;
            if ((RequireInteractionAdapter || (Body != null && Body.Interaction != null)) && !TrySense(null, out _)) return;
            if (_opRunning)
            {
                CommandOutcome oc;
                if (Body.TryTakeOutcome(out oc) && oc.Kind != BodyCommandKind.None)
                {
                    FinishOp(oc);
                    if (State != LinkState.Ready) return;
                }
            }
            long steps = World.Clock.Step;
            if (steps != _lastTickStep && steps % WorldController.TickEverySteps == 0)
            {
                _lastTickStep = steps;
                WorldMessage tick;
                ContractError terr;
                PoseSample pose = Rig != null ? Rig.LastPose : null;
                if (pose == null) { Block("Keine gemessene Pose für Tick"); return; }
                if (_gate.AppendTick(World.Clock.SimMs, pose.PoseSeq, PoseOf(pose), out tick, out terr)) SendReplay(tick);
                else { Block("Tick nicht gespeichert: " + terr); return; }
                if (_opRunning && _gate.State == GateState.Executing)
                {
                    WorldMessage progress;
                    ContractError perr;
                    var snap = new CaptureSnapshot
                    {
                        Frame = _windowObserve != null ? _windowObserve.Frame : "",
                        PoseSeq = Rig != null && Rig.LastPose != null ? Rig.LastPose.PoseSeq : 0,
                        Seq = _gate.LastSeq,
                        SimMs = World.Clock.SimMs,
                    };
                    if (!TrySense(false, out var progressSensed)) return;
                    if (_gate.AppendProgress(snap, progressSensed, World.Clock.SimMs, out progress, out perr))
                    {
                        SendReplay(progress);
                        if (Body.ActiveAchieved > 0.02f) AuditBoundary("during-motion");
                    }
                    else { Block("Fortschritt nicht gespeichert: " + perr); return; }
                }
            }
        }

        private void UpdateOpExecution()
        {
            if (!_opRunning || _gate == null) return;
            CommandOutcome oc;
            if (Body.TryTakeOutcome(out oc) && oc.Kind != BodyCommandKind.None)
            {
                FinishOp(oc);
            }
        }

        private void FinishOp(CommandOutcome outcome)
        {
            _opRunning = false;
            if (_gate == null) return;
            string status = outcome != null ? outcome.Status : null;
            if (status != "applied" && status != "no_effect" && status != "aborted")
            {
                Block("Kein eindeutig gemessenes Motorergebnis");
                return;
            }
            if (!TrySense(outcome.Contact, out var sensed)) return;
            PoseSample p = Rig != null ? Rig.LastPose : null;
            if (p == null) { Block("Keine gemessene Endpose"); return; }
            PoseFact pose = PoseOf(p);
            WorldMessage result;
            ContractError err;
            long simMs = World.Clock.SimMs;
            long poseSeq = p != null ? p.PoseSeq : 0;
            if (status == "applied") AuditBoundary("after-effect", outcome.Kind == BodyCommandKind.Interact);
            if (_gate.CompleteOperation(status, sensed, simMs, poseSeq, pose, out result, out err))
            {
                CompletedOps++;
                AuditBoundary("after-commit", outcome.Kind == BodyCommandKind.Interact);
                SendReplay(result);
            }
            else
            {
                ProtocolErrors++;
                Block("Ergebnis nicht gespeichert: " + err);
            }
        }

        private bool TrySense(bool? contact, out Sensed sensed)
        {
            sensed = new Sensed { Load = "none", Contact = contact };
            if (Body == null || (RequireInteractionAdapter && Body.Interaction == null))
            {
                Block("Interaktionszustand gesperrt: required body/adapter missing");
                return false;
            }
            if (Body.Interaction == null) return true;
            try
            {
                if (!Body.Interaction.isActiveAndEnabled ||
                    Body.Interaction.WorldRevision != Revision)
                {
                    Block("Interaktionszustand gesperrt: adapter disabled or wrong revision");
                    return false;
                }
                if (!Body.Interaction.TrySense(out sensed, out var error) || sensed == null ||
                    (sensed.Load != "none" && sensed.Load != "present"))
                {
                    Block("Interaktionszustand gesperrt: " + (error ?? "invalid load fact"));
                    return false;
                }
                sensed.Contact = contact;
                return true;
            }
            catch (Exception ex)
            {
                // A faulty extension may not silently turn into a fictional no_effect.
                Block("Interaktionszustand gesperrt: " + ex.Message);
                return false;
            }
        }

        private static PoseFact PoseOf(PoseSample p)
        {
            return new PoseFact { X = p.Feet.x, Y = p.Feet.y, Z = p.Feet.z,
                BodyYawDeg = p.BodyYawDeg, HeadYawDeg = p.HeadYawDeg, HeadPitchDeg = p.HeadPitchDeg };
        }

        private void InvalidateObservation()
        {
            if (Eyes != null) Eyes.CancelPending();
            _awaitingFrame = false;
            _frameId = null;
            _windowObserve = null;
            _windowPose = null;
            _windowAnswered = false;
        }

        private static bool SamePhysicalPose(PoseSample a, PoseSample b)
        {
            if (a == null || b == null) return false;
            return (a.Feet - b.Feet).sqrMagnitude <= 1e-6f &&
                Mathf.Abs(Mathf.DeltaAngle(a.BodyYawDeg, b.BodyYawDeg)) <= 0.1f &&
                Mathf.Abs(a.HeadYawDeg - b.HeadYawDeg) <= 0.1f &&
                Mathf.Abs(a.HeadPitchDeg - b.HeadPitchDeg) <= 0.1f;
        }

        public void CancelSynthetic()
        {
            if (_opRunning && LastProposalSource == "TESTTREIBER (synthetisch)") RequestPause();
        }

        public void RequestPause()
        {
            if (!Active || _manualPause || _stopRequested) return;
            _manualPause = true; // blocks physics before the next step
            InvalidateObservation();
            _ch.Disconnect(); // new session after explicit Resume; no stale control messages
            ContractError err;
            if (_gate != null && _gate.State != GateState.Disconnected && _gate.State != GateState.Reconciling &&
                _gate.State != GateState.Locked && _gate.State != GateState.Stopped)
                _gate.Pause(out err);
            World.PauseLocal();
            UpdateOpExecution();
            if (_gate != null && _gate.State != GateState.Disconnected)
                _gate.Disconnect(out err);
            if (State != LinkState.Blocked) { State = LinkState.LinkLost; LastStatus = "pausiert"; }
        }

        public void RequestResume()
        {
            if (!Active || _stopRequested || State == LinkState.Blocked) return;
            ContractError err;
            if (_gate != null && _gate.State == GateState.Disconnected && !_gate.AuthorizeResumeWhileDisconnected(out err))
            {
                Block("Resume gesperrt: " + err);
                return;
            }
            _manualPause = false;
            _needsExplicitResume = false;
            _nextConnect = 0f;
            if (State == LinkState.Ready && _gate != null && !_gate.IsPaused && !_gate.Blocked)
            {
                if (!World.Started) World.StartLocal();
                else World.ResumeLocal();
            }
        }

        public void RequestStop()
        {
            if (_stopRequested) return;
            RequestPause();
            _stopRequested = true;
            World.StopLocal();
        }

        // Fault injection is ONLY compiled into development Players. Explicit opt-in with
        // a dedicated test run directory is required. Real motor and journal code is unchanged.
#if KAKAPO_AUDIT_PROBE
        private bool _auditEnabled;
        private string _auditPoint;
        private int _auditInteractionOccurrence;
        private int _auditInteractionSeen;
        private void WriteAudit(string name, string point)
        {
            var p = Rig != null ? Rig.LastPose : null;
            string json = "{\"point\":" + JsonOut.Str(point) + ",\"seq\":" + JsonOut.Int(_gate != null ? _gate.LastSeq : -1) +
                ",\"sim_ms\":" + JsonOut.Int(World.Clock.SimMs) + ",\"running\":" + (World.Running ? "true" : "false") +
                ",\"pose\":" + (p == null ? "null" : "{\"x\":" + JsonOut.Num(p.Feet.x) + ",\"y\":" + JsonOut.Num(p.Feet.y) +
                    ",\"z\":" + JsonOut.Num(p.Feet.z) + ",\"yaw\":" + JsonOut.Num(p.BodyYawDeg) + "}") + "}";
            if (Body != null && Body.Interaction is SingleCubeInteraction cube)
            {
                var t = cube.Movable.transform.position;
                json = json.Substring(0, json.Length - 1) + ",\"cube\":{\"held\":" +
                    (cube.Held ? "true" : "false") + ",\"collider\":" + (cube.Movable.enabled ? "true" : "false") +
                    ",\"x\":" + JsonOut.Num(t.x) + ",\"y\":" + JsonOut.Num(t.y) + ",\"z\":" + JsonOut.Num(t.z) + "}}";
            }
            if (_windowObserve != null)
                json = json.Substring(0, json.Length - 1) + ",\"window_op\":" + JsonOut.Str(_windowObserve.Op) + "}";
            byte[] data = System.Text.Encoding.UTF8.GetBytes(json);
            using (var fs = new FileStream(Path.Combine(RunDirectory, name), FileMode.CreateNew, FileAccess.Write, FileShare.Read))
            { fs.Write(data, 0, data.Length); fs.Flush(true); }
        }
        private void AuditImageChunk()
        {
            WriteAudit("audit-image-window.json", "after-first-image-chunk");
            var watch = System.Diagnostics.Stopwatch.StartNew();
            while (!File.Exists(Path.Combine(RunDirectory, "audit-image-release")) &&
                   watch.ElapsedMilliseconds < 10000)
                System.Threading.Thread.Sleep(10);
            if (!File.Exists(Path.Combine(RunDirectory, "audit-image-release")))
                Environment.Exit(86);
        }
#endif
        [System.Diagnostics.Conditional("KAKAPO_AUDIT_PROBE")]
        private void ConfigureAudit()
        {
#if KAKAPO_AUDIT_PROBE
            var args = Environment.GetCommandLineArgs();
            _auditEnabled = Debug.isDebugBuild && Active && IsolatedTestMode && !string.IsNullOrEmpty(RunDirFromArgs()) && Array.IndexOf(args, "-kakapoAudit") >= 0;
            int i = Array.IndexOf(args, "-kakapoAuditPoint");
            if (_auditEnabled && i >= 0 && i+1 < args.Length) _auditPoint = args[i+1];
            int occurrence = Array.IndexOf(args, "-kakapoAuditInteractionOccurrence");
            if (_auditEnabled && occurrence >= 0 && occurrence + 1 < args.Length)
                int.TryParse(args[occurrence+1], out _auditInteractionOccurrence);
            if (_auditEnabled && Array.IndexOf(args, "-kakapoAuditImageDisconnect") >= 0)
                _ch.AuditAfterFirstImageChunk = AuditImageChunk;
#endif
        }
        [System.Diagnostics.Conditional("KAKAPO_AUDIT_PROBE")]
        private void AuditBoundary(string point, bool interaction = false)
        {
#if KAKAPO_AUDIT_PROBE
            if (!_auditEnabled || _auditPoint != point) return;
            if (_auditInteractionOccurrence > 0 &&
                (!interaction || ++_auditInteractionSeen != _auditInteractionOccurrence)) return;
            WriteAudit("audit-boundary.json", point);
            // External harness sends SIGKILL while the main thread is frozen at the exact boundary.
            // If the harness is lost, terminate rather than continuing an ambiguous operation.
            System.Threading.Thread.Sleep(30000);
            Environment.Exit(86);
#endif
        }
        [System.Diagnostics.Conditional("KAKAPO_AUDIT_PROBE")]
        private void AuditState(string state)
        {
#if KAKAPO_AUDIT_PROBE
            if (_auditEnabled && !File.Exists(Path.Combine(RunDirectory, "audit-state.json"))) WriteAudit("audit-state.json", state);
#endif
        }
        [System.Diagnostics.Conditional("KAKAPO_AUDIT_PROBE")]
        private void PollAuditResume()
        {
#if KAKAPO_AUDIT_PROBE
            if (!_auditEnabled || !_needsExplicitResume || !File.Exists(Path.Combine(RunDirectory, "audit-resume"))) return;
            File.Delete(Path.Combine(RunDirectory, "audit-resume"));
            RequestResume();
#endif
        }

        // ------------------------------------------------------------------ small JSON helpers

        private static string StrOf(JsonObject o, string key)
        {
            JsonValue v;
            if (o.TryGet(key, out v) && v is JsonString) return ((JsonString)v).Value;
            return null;
        }

        private static bool HasKeys(JsonObject o, params string[] keys)
        {
            if (o.Count != keys.Length) return false;
            foreach (string key in keys) if (!o.ContainsKey(key)) return false;
            return true;
        }

        private static bool ValidNullableId(JsonObject o, string key)
        {
            JsonValue v;
            return o.TryGet(key, out v) && (v is JsonNull || (v is JsonString && MessageParser.IsValidId(((JsonString)v).Value)));
        }

        private static string NullableStrOf(JsonObject o, string key)
        {
            JsonValue v;
            if (o.TryGet(key, out v) && v is JsonString) return ((JsonString)v).Value;
            return null;
        }

        private static long IntOf(JsonObject o, string key, long fallback)
        {
            JsonValue v;
            if (o.TryGet(key, out v) && v is JsonNumber)
            {
                var n = (JsonNumber)v;
                long parsed;
                if (n.IsInteger && long.TryParse(n.Raw, System.Globalization.NumberStyles.AllowLeadingSign,
                    System.Globalization.CultureInfo.InvariantCulture, out parsed) &&
                    parsed >= -1 && parsed <= ContractLimits.MaxSafeInteger) return parsed;
            }
            return fallback;
        }

        private static bool BoolOf(JsonObject o, string key, bool fallback)
        {
            JsonValue v;
            if (o.TryGet(key, out v) && v is JsonBool) return ((JsonBool)v).Value;
            return fallback;
        }
    }
}
