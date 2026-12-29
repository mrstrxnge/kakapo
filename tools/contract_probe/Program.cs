using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using Alpha.Contract;
using Alpha.Runtime;

// Real TCP + Python process + durable journals, independent of Unity and graphics.
// Motor outcomes are deliberately synthetic: this proves the protocol, not physics.
static class Program
{
    static void Check(bool condition, string detail) { if (!condition) throw new Exception(detail); }
    static string WaitLine(LoopbackChannel channel)
    {
        var clock = Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < 5000)
        {
            if (channel.TryDequeue(out var line)) return line;
            Check(channel.Connected, "channel closed: " + channel.LastError);
            Thread.Sleep(10);
        }
        throw new TimeoutException("no reply");
    }

    static void Send(LoopbackChannel channel, string data) => Check(channel.Send(data), channel.LastError);
    static string Binding(WorldGate gate) => "\"session\":" + JsonOut.Str(gate.Session) +
        ",\"generation\":" + JsonOut.Int(gate.Generation);
    static void Ctl(LoopbackChannel channel, WorldGate gate, string name, string extra = "") =>
        Send(channel, "{\"ctl\":" + JsonOut.Str(name) + "," + Binding(gate) + extra + "}");

    static void Replay(LoopbackChannel channel, WorldGate gate, WorldMessage record)
    {
        var replay = new WorldMessage { Kind = MessageKind.Replay, Session = gate.Session,
            Generation = gate.Generation, World = gate.Config.World, Revision = gate.Config.Revision,
            Line = gate.Config.Line, Record = record.Clone() };
        Send(channel, MessageWriter.ToJson(replay));
    }

    static WorldMessage Message(LoopbackChannel channel)
    {
        var line = WaitLine(channel);
        Check(MessageParser.TryParse(line, out var msg, out var err), "wire parse: " + err + " / " + line);
        return msg;
    }

    static void Handshake(LoopbackChannel channel, WorldGate gate, int port, string token)
    {
        Check(channel.Connect("127.0.0.1", port, 500), channel.LastError);
        Send(channel, "{\"ctl\":\"auth\",\"token\":" + JsonOut.Str(token) + ",\"wire_version\":" + LoopbackChannel.WireVersion + "}");
        using var hello = JsonDocument.Parse(WaitLine(channel));
        Check(hello.RootElement.GetProperty("ctl").GetString() == "hello" && hello.RootElement.GetProperty("wire_version").GetInt32() == LoopbackChannel.WireVersion, "no compatible hello");
        var offer = hello.RootElement.GetProperty("offer");
        var op = offer.GetProperty("open_op");
        Check(gate.Connect(new HandshakeOffer {
            Version = offer.GetProperty("version").GetInt32(), World = offer.GetProperty("world").GetString(),
            Revision = offer.GetProperty("revision").GetString(), Line = offer.GetProperty("line").GetString(),
            ProfileKey = offer.GetProperty("profile_key").GetString(), ServiceProcessedSeq = offer.GetProperty("processed_seq").GetInt64(),
            ServiceSimMs = offer.GetProperty("sim_ms").GetInt64(), ServiceOpenOp = op.ValueKind == JsonValueKind.Null ? null : op.GetString(),
            ServicePaused = offer.GetProperty("paused").GetBoolean()
        }, out var outcome), "handshake rejected: " + outcome.Error);
        Ctl(channel, gate, "begin");
        foreach (var r in gate.Journal) Replay(channel, gate, r);
        Ctl(channel, gate, "sync", ",\"processed_seq\":" + gate.LastSeq + ",\"sim_ms\":" + gate.LastSimMs +
            ",\"open_op\":" + (gate.UnfinishedOp == null ? "null" : JsonOut.Str(gate.UnfinishedOp)));
        using var synced = JsonDocument.Parse(WaitLine(channel));
        Check(synced.RootElement.GetProperty("ctl").GetString() == "synced", "sync not confirmed");
        Check(synced.RootElement.GetProperty("processed_seq").GetInt64() == gate.LastSeq, "sync seq mismatch");
        Check(synced.RootElement.GetProperty("session").GetString() == gate.Session, "sync session mismatch");
        Check(gate.ConfirmReconciled(out var error), "confirm refused " + error);
        Ctl(channel, gate, "ready");
    }

    static int Main(string[] args)
    {
        string repo = Path.GetFullPath(args[0]);
        string tmp = Path.Combine(Path.GetTempPath(), "kakapo_contract_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        string run = Path.Combine(tmp, "run"), profile = Path.Combine(tmp, "profile");
        var start = new ProcessStartInfo("python3") { UseShellExecute=false, RedirectStandardOutput=true, RedirectStandardError=true };
        foreach (var a in new[] {Path.Combine(repo,"service/run_deterministic_service.py"),"--rundir",run,
            "--profile-root",profile,"--world","alpha01","--revision","r1","--line","b1",
            "--script","gehen:0.4","--drop-acks","1"}) start.ArgumentList.Add(a);
        start.Environment["PYTHONDONTWRITEBYTECODE"]="1";
        Process proc = Process.Start(start);
        try
        {
            var clock = Stopwatch.StartNew();
            string info = Path.Combine(run,"service.json");
            while (!File.Exists(info) && clock.ElapsedMilliseconds < 10000) { Check(!proc.HasExited,"service exited"); Thread.Sleep(20); }
            using var metadata = JsonDocument.Parse(File.ReadAllText(info));
            int port = metadata.RootElement.GetProperty("port").GetInt32();
            string token = metadata.RootElement.GetProperty("token").GetString();
            string key = metadata.RootElement.GetProperty("profile_key").GetString();
            string path = Path.Combine(run, "probe_world.jsonl");
            Check(FileWorldJournal.Open(path,true,out var journal,out var e),e);
            using (journal)
            using (var ch = new LoopbackChannel())
            {
                var gate = new WorldGate(new GateConfig { World="alpha01", Revision="r1", Line="b1", ProfileKey=key, Sink=journal },new VirtualClock());
                Handshake(ch,gate,port,token);
                var pose = new PoseFact { X=0,Y=0,Z=-1.8 };
                Check(gate.AppendTick(0,1,pose,out var tick,out var err),"start tick "+err);
                Replay(ch,gate,tick);
                Check(gate.OpenWindow(new CaptureSnapshot { Frame="f1", PoseSeq=1, Seq=0, SimMs=0, ImageWidth=16, ImageHeight=16 },1000,out var obs,out err),"observe "+err);
                // Synthetic PNG, not a Unity sensor: the real Player tests verify actual rendered image bytes.
                Check(ch.SendObservation(obs,Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAABAAAAAQCAIAAACQkWg2AAAAEElEQVR4nGNgGAWjYBTAAAADEAABPywr7AAAAABJRU5ErkJggg==")),"synthetic PNG wire transfer");
                var proposal = Message(ch);
                Check(gate.ReceivePropose(proposal,out err)==ProposalDisposition.Accepted,"accept "+err);
                Replay(ch,gate,gate.Journal.Last());
                // synthetic end state, no physical motion is claimed
                pose.Z=-1.4;
                Check(gate.CompleteOperation("applied",new Sensed(),100,2,pose,out var result,out err),"result "+err);
                Replay(ch,gate,result);
                Thread.Sleep(150);
                Check(!ch.TryDequeue(out _),"first ACK was not dropped");
                // Wait for the Python snapshot, then really kill the isolated child while its
                // result ACK is still lost. Recreate both protocol endpoints from durable files.
                string snapshotPath = Path.Combine(profile,"snapshot","profile.json");
                var settle = Stopwatch.StartNew();
                while (settle.ElapsedMilliseconds < 5000)
                {
                    using var snap = JsonDocument.Parse(File.ReadAllText(snapshotPath));
                    if (snap.RootElement.GetProperty("records").GetInt64() >= 3) break;
                    Thread.Sleep(10);
                }
                Check(settle.ElapsedMilliseconds < 5000,"Python result not durably applied");
                proc.Kill(); proc.WaitForExit(); proc.Dispose();
                ch.Disconnect();
                Check(gate.Disconnect(out err),"disconnect "+err);
                File.Delete(info);
                start.ArgumentList[start.ArgumentList.Count-1]="0";
                proc=Process.Start(start);
                clock.Restart();
                while (!File.Exists(info) && clock.ElapsedMilliseconds < 10000) {Check(!proc.HasExited,"restart exited");Thread.Sleep(20);}
                using var restarted=JsonDocument.Parse(File.ReadAllText(info));
                port=restarted.RootElement.GetProperty("port").GetInt32();
                token=restarted.RootElement.GetProperty("token").GetString();
                Check(restarted.RootElement.GetProperty("profile_key").GetString()==key,"profile identity changed after kill");
                // Recreate gate from the on-disk records (only synthetic pose facts here).
                var gate2=new WorldGate(new GateConfig { World="alpha01",Revision="r1",Line="b1",ProfileKey=key,Sink=journal },new VirtualClock());
                Check(gate2.Restore(journal.SnapshotRecords(),out err),"restore failed "+err);
                Check(gate2.LastSimMs==100 && gate2.Journal.Last().Pose.Z==-1.4,"pose/time changed on restore");
                Handshake(ch,gate2,port,token);
                Check(gate2.PendingResult != null,"lost acknowledgement state not reconstructed");
                Replay(ch,gate2,gate2.PendingResult);
                var ack=Message(ch);
                Check(ack.Session==gate2.Session,"stale session in ACK");
                Check(gate2.ReceiveAck(ack,out err),"fresh ack refused "+err);
                Check(gate2.AppendTick(200,3,pose,out tick,out err),"pose tick "+err);
                Replay(ch,gate2,tick);
                Thread.Sleep(100);
                var plines=File.ReadAllLines(Path.Combine(profile,"journal.jsonl"));
                Check(plines.Length==gate2.Journal.Count,"different journal lengths");
                for(int i=0;i<plines.Length;i++) {
                    Check(MessageParser.TryParse(plines[i],out var p,out err),"invalid python record "+err);
                    Check(MessageWriter.ToJson(p)==MessageWriter.ToJson(gate2.Journal[i]),"content mismatch at "+i);
                }
                Console.WriteLine("PASS: real TCP/Python handshake, durable accept, synthetic result, lost ACK, actual Python process kill/restart, fresh-session replay, complete journal equality");
            }
        }
        finally
        {
            if (!proc.HasExited) { proc.Kill(); proc.WaitForExit(); }
            proc.Dispose();
            Directory.Delete(tmp,true);
        }
        return 0;
    }
}
