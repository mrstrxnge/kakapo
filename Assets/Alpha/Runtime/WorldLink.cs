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
        public long WindowMs = 8000;
        public float ReconnectInterval = 0.5f;
        /// <summary>Isolated test mode: synthetic proposals (T) are allowed through the same gate path.</summary>
        public bool IsolatedTestMode = true;

        public LinkState State { get; private set; } = LinkState.Off;
        public string LastStatus { get; private set; } = "aus";
        public string LastError { get; private set; }
        public WorldGate Gate => _gate;
        public FileWorldJournal Journal => _journal;
        public MonoClock Clock => _clock;
        public bool AllowSynthetic => IsolatedTestMode;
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

        private void Subscribe()
        {
            if (_subscribed || World == null) return;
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
            State = LinkState.Blocked;
            LastStatus = "GESPERRT";
            if (World != null && World.Running) World.Pause();
        }

        private void Update()
        {
            if (!Active || World == null) return;
            if (string.IsNullOrEmpty(RunDirectory)) RunDirectory = Path.Combine(Application.persistentDataPath, "run");
            if (World.Running && State != LinkState.Ready) World.Pause();
            if (State == LinkState.Off) State = LinkState.NoService;

            if (State == LinkState.Handshaking || State == LinkState.Ready)
            {
                if (!_ch.Connected) OnLinkLost();
            }
            if (State == LinkState.NoService || State == LinkState.LinkLost) TickReconnect();

            string line;
            while ((State == LinkState.Handshaking || State == LinkState.Ready) && _ch.TryDequeue(out line))
            {
                HandleLine(line);
            }
            if (State != LinkState.Ready || _gate == null) return;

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
                if (Eyes.TryRequest(World.WorldSeq, out fid, out ferr))
                {
                    _awaitingFrame = true;
                    _frameId = fid;
                }
            }
            if (_awaitingFrame)
            {
                EyeSensor.CapturedFrame frame;
                if (Eyes.TryGetReady(_frameId, out frame))
                {
                    _awaitingFrame = false;
                    _frameId = null;
                    // A late frame is dropped, never relabelled: it may only open a window while
                    // the world is still Ready and running and the frame itself is valid.
                    if (State == LinkState.Ready && _gate.State == GateState.Ready && World.Running && frame != null && frame.Ok)
                    {
                        var snap = new CaptureSnapshot { Frame = frame.FrameId, PoseSeq = frame.PoseSeq, Seq = _gate.LastSeq, SimMs = frame.SimMs };
                        WorldMessage observe;
                        ContractError oerr;
                        if (_gate.OpenWindow(snap, WindowMs, out observe, out oerr))
                        {
                            _windowObserve = observe;
                            _windowAnswered = false;
                            WindowsOpened++;
                            SendWorld(observe);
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
            if (State == LinkState.Handshaking || State == LinkState.Ready || State == LinkState.Blocked) return;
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
            if (!TryReadServiceInfo(infoPath, out port, out token, out profileKey, out serr))
            {
                State = LinkState.NoService;
                LastStatus = "service.json unlesbar: " + serr;
                return;
            }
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
            LastStatus = "verbinde …";
            SendCtl("auth", "\"token\":" + JsonOut.Str(token));
        }

        private bool Bind(string profileKey, out string error)
        {
            error = null;
            try
            {
                _clock = new MonoClock();
                string journalPath = Path.Combine(RunDirectory, FileWorldJournal.FileName);
                FileWorldJournal opened;
                if (!FileWorldJournal.Open(journalPath, true, out opened, out error)) return false;
                _journal = opened;
                List<WorldMessage> records = new List<WorldMessage>(opened.LoadedRecords);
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
                }
                _bound = true;
                Subscribe();
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        private static bool TryReadServiceInfo(string path, out int port, out string token, out string profileKey, out string error)
        {
            port = 0; token = null; profileKey = null; error = null;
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
                if (!o.TryGet("port", out v) || !(v is JsonNumber)) { error = "port missing"; return false; }
                port = (int)((JsonNumber)v).Value;
                if (!o.TryGet("token", out v) || !(v is JsonString)) { error = "token missing"; return false; }
                token = ((JsonString)v).Value;
                if (!o.TryGet("profile_key", out v) || !(v is JsonString)) { error = "profile_key missing"; return false; }
                profileKey = ((JsonString)v).Value;
                return port > 0 && port < 65536;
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
            _awaitingFrame = false;
            _frameId = null;
            if (World.Running) World.Pause();          // interrupts a running command with a real outcome
            UpdateOpExecution();                       // finalize honestly from the measured outcome
            ContractError derr;
            _gate.Disconnect(out derr);
            _nextConnect = Time.unscaledTime + ReconnectInterval;
        }

        private void SendCtl(string ctl, string extra = null)
        {
            _ch.Send("{\"ctl\":" + JsonOut.Str(ctl) + (string.IsNullOrEmpty(extra) ? "" : "," + extra) + "}");
        }

        private void SendWorld(WorldMessage message)
        {
            _ch.Send(MessageWriter.ToJson(message));
        }

        private void SendReplay(WorldMessage record)
        {
            if (record == null) return;
            var replay = new WorldMessage
            {
                Kind = MessageKind.Replay,
                Session = record.Session,
                World = record.World,
                Revision = record.Revision,
                Line = record.Line,
                Generation = record.Generation,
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
                if (offerObj == null) { BadInboundFrames++; return; }
                HandleHello(offerObj);
            }
            else if (ctl == "error")
            {
                JsonValue ev;
                string err = frame.TryGet("error", out ev) && ev is JsonString ? ((JsonString)ev).Value : "service error";
                ProtocolErrors++;
                LastError = err;
                if (err.StartsWith("journal", StringComparison.Ordinal)) Block("Dienst: " + err);
            }
        }

        private void HandleHello(JsonObject offerObj)
        {
            if (_gate == null || State == LinkState.Blocked) return;
            if (_gate.State != GateState.Disconnected)
            {
                ProtocolErrors++;
                return;
            }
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
            for (int i = 0; i < outcome.Replays.Count; i++) SendWorld(outcome.Replays[i]);
            ContractError cerr;
            if (!_gate.ConfirmReconciled(out cerr))
            {
                // e.g. an accepted operation from a crashed run is still open: locked, no fabricated result
                SendCtl("blocked", "\"error\":" + JsonOut.Str(cerr.ToString()));
                Block("offene Operation: " + cerr);
                return;
            }
            if (_gate.LastSeq < 0)
            {
                // start tick seq 0 at sim_ms 0 (first persisted event of the line)
                WorldMessage startTick;
                ContractError terr;
                if (_gate.AppendTick(0, out startTick, out terr)) SendReplay(startTick);
            }
            SendCtl("ready", "\"session\":" + JsonOut.Str(_gate.Session) + ",\"generation\":" + JsonOut.Int(_gate.Generation));
            State = LinkState.Ready;
            LastStatus = "verbunden";
            LastError = null;
            if (!World.Started) World.StartSimulation();
            else if (World.Paused && !World.Stopped) World.ResumeFromPause();
        }

        // ------------------------------------------------------------------ decision / execution

        private void HandlePropose(WorldMessage proposal, bool synthetic)
        {
            ContractError err;
            ProposalDisposition disp = _gate.ReceivePropose(proposal, out err);
            if (disp == ProposalDisposition.Accepted)
            {
                AcceptedOps++;
                _windowObserve = null;
                if (synthetic) { SyntheticProposals++; LastProposalSource = "TESTTREIBER (synthetisch)"; }
                else { ServiceProposals++; LastProposalSource = "Dienst"; }
                // the gate persisted the accept reservation before returning Accepted: forward it now
                var journal = _gate.Journal;
                if (journal.Count > 0) SendReplay(journal[journal.Count - 1]);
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
            }
        }

        /// <summary>Test driver entry: a clearly synthetic proposal goes through the same gate path as the service.</summary>
        public bool InjectSyntheticAction(ActionSpec action, out string error)
        {
            error = null;
            if (!AllowSynthetic) { error = "synthetische Vorschläge nur im isolierten Testmodus"; return false; }
            if (State != LinkState.Ready || _gate == null) { error = "Link nicht bereit"; return false; }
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
            HandlePropose(proposal, true);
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
            if (_opRunning)
            {
                CommandOutcome oc;
                if (Body.TryTakeOutcome(out oc) && oc.Kind != BodyCommandKind.None)
                {
                    FinishOp(oc);
                }
            }
            long steps = World.StepsExecuted;
            if (steps != _lastTickStep && steps % WorldController.TickEverySteps == 0)
            {
                _lastTickStep = steps;
                WorldMessage tick;
                ContractError terr;
                if (_gate.AppendTick(World.Clock.SimMs, out tick, out terr)) SendReplay(tick);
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
                    if (_gate.AppendProgress(snap, new Sensed { Contact = false, Load = "none" }, World.Clock.SimMs, out progress, out perr))
                    {
                        SendReplay(progress);
                    }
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
            string status = outcome != null ? outcome.Status : "aborted";
            if (status != "applied" && status != "no_effect" && status != "aborted") status = "aborted";
            var sensed = new Sensed { Contact = false, Load = "none" };
            PoseSample p = Rig != null ? Rig.LastPose : null;
            PoseFact pose = p != null
                ? new PoseFact { X = p.Feet.x, Y = p.Feet.y, Z = p.Feet.z, BodyYawDeg = p.BodyYawDeg, HeadYawDeg = p.HeadYawDeg, HeadPitchDeg = p.HeadPitchDeg }
                : null;
            WorldMessage result;
            ContractError err;
            long simMs = World.Clock.SimMs;
            long poseSeq = p != null ? p.PoseSeq : 0;
            if (_gate.CompleteOperation(status, sensed, simMs, poseSeq, pose, out result, out err))
            {
                CompletedOps++;
                SendReplay(result);
            }
            else
            {
                ProtocolErrors++;
                LastError = "complete: " + err;
            }
        }

        // ------------------------------------------------------------------ small JSON helpers

        private static string StrOf(JsonObject o, string key)
        {
            JsonValue v;
            if (o.TryGet(key, out v) && v is JsonString) return ((JsonString)v).Value;
            return null;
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
            if (o.TryGet(key, out v) && v is JsonNumber) return (long)((JsonNumber)v).Value;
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
