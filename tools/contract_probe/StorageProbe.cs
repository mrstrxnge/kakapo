using System;
using System.IO;
using System.Diagnostics;
using System.Threading;
using Alpha.Contract;
using Alpha.Runtime;
class StorageProbe {
 static WorldMessage Tick(long seq) => new WorldMessage {Kind=MessageKind.Tick,Session="s1",World="w1",Revision="r1",Line="b1",Generation=1,Seq=seq,FromMs=seq==0?0:(seq-1)*100,SimMs=seq*100};
 static void Check(bool ok,string msg){if(!ok)throw new Exception(msg);}
 static int Main(string[] args){
  if(args.Length>0){bool ok=FileWorldJournal.Open(args[0],false,out var second,out var er);second?.Close();return ok?3:0;}
  string root=Path.Combine(Path.GetTempPath(),"kakapo_linux_storage_"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
  foreach(string mode in new[]{"replace","remove","same-size"}){
   string path=Path.Combine(root,mode+".jsonl"); Check(FileWorldJournal.Open(path,true,out var journal,out var err),err);
   using(journal){Check(journal.TryAppend(Tick(0),out err),err);var child=new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST")??"dotnet"){UseShellExecute=false};child.ArgumentList.Add(typeof(StorageProbe).Assembly.Location);child.ArgumentList.Add(path);using(var p=Process.Start(child)){p.WaitForExit();Check(p.ExitCode==0,"another process acquired writer");}
    // POSIX external operations from a separate Python process, not through .NET FileShare.
    var psi=new ProcessStartInfo("python3"){UseShellExecute=false};psi.ArgumentList.Add("-c");psi.ArgumentList.Add("import os,sys,pathlib,shutil; p=pathlib.Path(sys.argv[1]); m=sys.argv[2]; moved=p.with_suffix('.moved'); data=p.read_bytes(); (p.rename(moved),p.write_bytes(data)) if m=='replace' else p.unlink() if m=='remove' else p.write_bytes(b'X'+data[1:])");psi.ArgumentList.Add(path);psi.ArgumentList.Add(mode);using(var p=Process.Start(psi)){p.WaitForExit();Check(p.ExitCode==0,"external fault script failed");}
    Check(!journal.TryAppend(Tick(1),out err)&&journal.Poisoned,"failed to poison "+mode);Console.WriteLine("PASS "+mode+"; cross-process exclusive writer; "+err);
   }
  }
  return 0;
 }
}
