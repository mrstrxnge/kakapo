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
        private bool _testProfile;

        public LinkState State { get; private set; } = LinkState.Off;
        public string LastStatus { get; private set; } = "aus";
        public string LastError { get; private set; }
        public WorldGate Gate => _gate;
        public FileWorldJournal Journal => _journal;
        public MonoClock Clock => _clock;
        public bool AllowSynthetic => _testProfile;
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
        public bool OpSynthetic => _opSynthetic;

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
        private bool _opSynthetic;
        private bool _handshakeAwaitConfirm;
        private bool _pausedHandled;
        private long _requestSeq = -1;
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
            if (State == LinkState.Ready && _gate != null && _gate.IsLocked)
            {
                Block("Gate gesperrt: " + _gate.LockCode);
            }
            if (State != LinkState.Ready || _gate == null) return;

            HandlePauseTransitions();

            if (_gate.State == GateState.AwaitingChoice)
            {
                WindowClosedInfo closed;
                if (_gate.Poll(out closed))
                {
                    _windowObserve = null;
                    _windowAnswered = false;
                }
            }

            // A pending capture request is invalidated (never relabelled) when the world leaves the
            // valid state: pause, stop, link loss or a gate that is no longer Ready.
            if (_awaitingFrame && (World.Paused || !World.Running || _gate.State != GateState.Ready))
            {
                _awaitingFrame = false;
                _frameId = null;
            }

            // Open the next decision window: capture a fresh eye frame, then observe.
            if (_gate.State == GateState.Ready && World.Running && !_awaitingFrame)
            {
                string fid, ferr;
                if (Eyes.TryRequest(_gate.LastSeq, out fid, out ferr))
                {
                    _awaitingFrame = true;
                    _frameId = fid;
                    _requestSeq = _gate.LastSeq; // binding frozen at request time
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
                        var snap = new CaptureSnapshot
                        {
                            Frame = frame.FrameId,
                            PoseSeq = frame.PoseSeq,
                            Seq = _requestSeq,
                            SimMs = frame.SimMs,
                        };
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

        /// <summary>
        /// Central pause/resume transition (review P0-4): a human pause first invalidates the gate
        /// generation and closes acceptance, then the interrupted operation is finalized from its
        /// measured outcome; a human resume is an explicit controlled handover (generation, ready).
        /// </summary>
        private void HandlePauseTransitions()
        {
            if (World.Paused && !_pausedHandled)
            {
                ContractError perr;
                if (_gate.Pause(out perr))
                {
                    SendCtl("generation", "\"session\":" + JsonOut.Str(_gate.Session) + ",\"generation\":" + JsonOut.Int(_gate.Generation));
                    _pausedHandled = true;
                    UpdateOpExecution(); // the interrupted op is finalized from its measured outcome (Paused is legal)
                }
            }
            if (!World.Paused && World.Running && _pausedHandled)
            {
                if (_gate.State == GateState.Paused)
                {
                    ContractError rerr;
                    if (!_gate.Resume(out rerr)) { Block("Resume: " + rerr); return; }
                    SendCtl("generation", "\"session\":" + JsonOut.Str(_gate.Session) + ",\"generation\":" + JsonOut.Int(_gate.Generation));
                }
                ContractError cerr = default;
                if (_gate.State != GateState.Reconciling || !_gate.ConfirmReconciled(out cerr))
                {
                    Block("Resume-Abgleich: " + cerr);
                    return;
                }
                SendCtl("ready", "\"session\":" + JsonOut.Str(_gate.Session) + ",\"generation\":" + JsonOut.Int(_gate.Generation));
                _pausedHandled = false;
            }
        }

        private bool CheckOrWriteBinding(string path, bool journalHasRecords, string profileKey, out string error)
        {
            error = null;
            try
            {
                if (File.Exists(path))
                {
                    JsonValue root;
                    ContractError perr;
                    if (!StrictJson.TryParse(File.ReadAllText(path), out root, out perr))
                    {
                        error = "world_binding.json unreadable: " + perr;
                        return false;
                    }
                    var o = root as JsonObject;
                    if (o == null)
                    {
                        error = "world_binding.json invalid";
                        return false;
                    }
                    if (StrOf(o, "profile_key") != profileKey || StrOf(o, "world") != World.WorldId ||
                        StrOf(o, "revision") != Revision || StrOf(o, "line") != World.LineId)
                    {
                        error = "this line is durably bound to another profile/binding; a new service.json is refused";
                        return false;
                    }
                    return true;
                }
                if (journalHasRecords)
                {
                    error = "world binding file missing for an existing journal";
                    return false;
                }
                string json = "{\"profile_key\":" + JsonOut.Str(profileKey) +
                              ",\"world\":" + JsonOut.Str(World.WorldId) +
                              ",\"revision\":" + JsonOut.Str(Revision) +
                              ",\"line\":" + JsonOut.Str(World.LineId) + "}";
                string tmp = path + ".tmp";
                File.WriteAllText(tmp, json);
                File.Move(tmp, path);
                return true;
            }
            catch (Exception ex)
            {
                error = "binding check failed: " + ex.Message;
                return false;
            }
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
                _testProfile = File.Exists(Path.Combine(RunDirectory, "TESTPROFILE"));
                string journalPath = Path.Combine(RunDirectory, FileWorldJournal.FileName);
                string bindingPath = Path.Combine(RunDirectory, "world_binding.json");
                FileWorldJournal opened;
                if (!FileWorldJournal.Open(journalPath, true, out opened, out error)) return false;
                _journal = opened;
                List<WorldMessage> records = new List<WorldMessage>(opened.LoadedRecords);
                string bindErr;
                if (!CheckOrWriteBinding(bindingPath, records.Count > 0, profileKey, out bindErr))
                {
                    _journal.Close();
                    _journal = null;
                    error = bindErr;
                    return false;
                }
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
                    // Restore is restoring the WORLD too: authoritative seq, sim clock and the last
                    // measured pose stored with a confirmed result (never re-executed).
                    PoseSample pose = null;
                    for (int i = records.Count - 1; i >= 0; i--)
                    {
                        WorldMessage rp = records[i];
                        if (rp.Kind == MessageKind.Result && rp.Pose != null)
                        {
                            pose = new PoseSample
                            {
                                PoseSeq = rp.PoseSeq,
                                SimMs = rp.SimMs,
                                Feet = new Vector3((float)rp.Pose.X, (float)rp.Pose.Y, (float)rp.Pose.Z),
                                BodyYawDeg = (float)rp.Pose.BodyYawDeg,
                                HeadYawDeg = (float)rp.Pose.HeadYawDeg,
                                HeadPitchDeg = (float)rp.Pose.HeadPitchDeg,
                            };
                            break;
                        }
                    }
                    World.RestoreStateFromJournal(_gate.LastSimMs, _gate.LastSeq, pose);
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
            _pausedHandled = false;
            _handshakeAwaitConfirm = false;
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
            // Envelope always carries the CURRENT binding; the embedded record keeps its historical origin.
            var replay = new WorldMessage
            {
                Kind = MessageKind.Replay,
                Session = _gate.Session,
                World = World.WorldId,
                Revision = Revision,
                Line = World.LineId,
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
                    if (State != LinkState.Ready || !World.Running || _gate.State != GateState.AwaitingChoice)
                    {
                        ProtocolErrors++;
                        return;
                    }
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
            else if (ctl == "confirmed")
            {
                OnConfirmed(frame);
            }
            else if (ctl == "generation_ok")
            {
                // controlled generation handover acknowledged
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
            // Bilateral handshake: the service must confirm the durable state it really stored
            // (seq, sim time, open op) before reconciliation is confirmed and the link becomes Ready.
            _handshakeAwaitConfirm = true;
            State = LinkState.Handshaking;
            LastStatus = "Abgleich läuft …";
            SendCtl("sync", "\"seq\":" + JsonOut.Int(_gate.LastSeq));
        }

        private void OnConfirmed(JsonObject o)
        {
            if (State != LinkState.Handshaking || _gate == null || !_handshakeAwaitConfirm)
            {
                ProtocolErrors++;
                return;
            }
            long processed = IntOf(o, "processed_seq", -2);
            long sim = IntOf(o, "sim_ms", -1);
            string openOp = NullableStrOf(o, "open_op");
            string expectedOpen = _gate.OpenOp; // accepted, unfinished op restored from the journal (or null)
            if (processed != _gate.LastSeq || sim != _gate.LastSimMs || (openOp ?? "") != (expectedOpen ?? ""))
            {
                SendCtl("blocked", "\"error\":" + JsonOut.Str("reconcile mismatch"));
                Block("Abgleich: Dienst " + processed + "/" + sim + "/" + (openOp ?? "-") +
                      " vs Welt " + _gate.LastSeq + "/" + _gate.LastSimMs + "/" + (expectedOpen ?? "-"));
                return;
            }
            ContractError cerr;
            if (!_gate.ConfirmReconciled(out cerr))
            {
                // e.g. an accepted operation from a crashed run is still open: locked, no fabricated result
                SendCtl("blocked", "\"error\":" + JsonOut.Str(cerr.ToString()));
                Block("Bestätigung: " + cerr);
                return;
            }
            _handshakeAwaitConfirm = false;
            // First persisted event of the line is the start tick at sim_ms 0 (only after the confirmed
            // reconciliation; a storage failure here is a lock, never Ready).
            WorldMessage startTickToSend = null;
            if (_gate.LastSeq < 0)
            {
                WorldMessage startTick;
                ContractError terr;
                if (!_gate.AppendTick(0, out startTick, out terr))
                {
                    SendCtl("blocked", "\"error\":" + JsonOut.Str(terr.ToString()));
                    Block("Start-Tick: " + terr);
                    return;
                }
                startTickToSend = startTick;
            }
            SendCtl("ready", "\"session\":" + JsonOut.Str(_gate.Session) + ",\"generation\":" + JsonOut.Int(_gate.Generation));
            if (startTickToSend != null) SendReplay(startTickToSend); // after ready: only the active binding may send
            State = LinkState.Ready;
            LastStatus = "verbunden (P = Simulation starten)";
            LastError = null;
            // NO automatic start/resume: the human owns P; a human pause survives reconnects.
            World.SyncWorldSeq(_gate.LastSeq);
        }

        // ------------------------------------------------------------------ decision / execution

        private bool HandlePropose(WorldMessage proposal, bool synthetic)
        {
            // The motor boundary: a proposal is only ever accepted for an open gate window while
            // the simulation is really running (a pause/lock/stop never lets an old action through).
            if (_gate == null || _gate.State != GateState.AwaitingChoice || !World.Running)
            {
                ProtocolErrors++;
                return false;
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
                var journal = _gate.Journal;
                if (journal.Count > 0) SendReplay(journal[journal.Count - 1]);
                BodyCommand cmd = ToCommand(proposal.Action);
                string berr;
                if (cmd.Kind != BodyCommandKind.None && Body.TryStart(cmd, out berr))
                {
                    _opRunning = true;
                    _opSynthetic = synthetic;
                }
                else
                {
                    // the motor could not start: no motion happened, report that honestly
                    FinishOp(new CommandOutcome { Kind = BodyCommandKind.None, Status = "no_effect" });
                }
                return true;
            }
            if (disp == ProposalDisposition.Rejected)
            {
                ProtocolErrors++;
            }
            return false;
        }

        /// <summary>T switched off / pending synthetic action cancelled: a running synthetic op is aborted measured.</summary>
        public bool CancelSyntheticOp(out string note)
        {
            note = "";
            if (!_opRunning || !_opSynthetic || Body == null) return false;
            Body.Interrupt("test_driver_off");
            note = "synthetischer Auftrag gemessen abgebrochen";
            UpdateOpExecution();
            return true;
        }

        /// <summary>Test driver entry: a clearly synthetic proposal goes through the same gate path as the service.</summary>
        public bool InjectSyntheticAction(ActionSpec action, out string error)
        {
            error = null;
            if (!AllowSynthetic) { error = "synthetische Vorschläge nur im isolierten Testmodus"; return false; }
            if (State != LinkState.Ready || _gate == null) { error = "Link nicht bereit"; return false; }
            if (!World.Running || _gate.State != GateState.AwaitingChoice || _windowObserve == null || _windowAnswered)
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
            return HandlePropose(proposal, true);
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
                else { Block("Tick: " + terr); return; }
                World.SyncWorldSeq(_gate.LastSeq);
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
                        World.SyncWorldSeq(_gate.LastSeq);
                    }
                    else { Block("Progress: " + perr); }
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
            _opSynthetic = false;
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
                World.SyncWorldSeq(_gate.LastSeq);
            }
            else
            {
                ProtocolErrors++;
                LastError = "complete: " + err;
                Block("Resultat: " + err);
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
