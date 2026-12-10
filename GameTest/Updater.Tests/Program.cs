using System.Security.Cryptography;
using System.Diagnostics;
using System.Reflection;
var id=new string('a',64);
var roots=new[]{"GameData","Assets"};
(string Path,long Size,string Hash)[] Entries()=>roots.Select(n=>(n+"/test.json",3L,Convert.ToHexString(SHA256.HashData("new"u8)).ToLowerInvariant())).ToArray();
if(args.Length==3 && args[0]=="child") {
 using var gate=InstallTransaction.Acquire(args[1]);
 InstallTransaction.Apply(args[1],args[1]+"-stage",id,2,Entries(),CancellationToken.None,p=>{if(p==args[2]) Environment.Exit(77);});
 return 0;
}
foreach(var point in new[]{"prepared","backup-GameData","install-GameData","backup-Assets","install-Assets","committed","normal"}) {
 var root=Path.Combine(Path.GetTempPath(),"patch-test-"+Guid.NewGuid().ToString("N")); var stage=root+"-stage";
 try {
  foreach(var n in roots) { Directory.CreateDirectory(Path.Combine(root,n)); Directory.CreateDirectory(Path.Combine(stage,n)); File.WriteAllText(Path.Combine(root,n,"test.json"),"old"); File.WriteAllText(Path.Combine(stage,n,"test.json"),"new"); }
  var psi=new ProcessStartInfo(Environment.ProcessPath!){UseShellExecute=false};
  if(Path.GetFileNameWithoutExtension(Environment.ProcessPath!).Equals("dotnet",StringComparison.OrdinalIgnoreCase)) psi.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
  psi.ArgumentList.Add("child"); psi.ArgumentList.Add(root); psi.ArgumentList.Add(point);
  using var child=Process.Start(psi)!; if(!child.WaitForExit(30000)){child.Kill(true);child.WaitForExit();throw new Exception("Timeout");}
  if(child.ExitCode!=(point=="normal"?0:77)) throw new Exception("Unexpected child exit: "+child.ExitCode);
  InstallTransaction.Recover(root); InstallTransaction.Recover(root);
  foreach(var n in roots) if(File.ReadAllText(Path.Combine(root,n,"test.json"))!=(point is "committed" or "normal"?"new":"old")) throw new Exception("Recovery failed: "+point);
  InstallTransaction.CheckReady(root);
  bool committed=point is "committed" or "normal";
  if(File.Exists(Path.Combine(root,".patch-release"))!=committed) throw new Exception("Unexpected release state");
  InstallTransaction.CheckSequence(root,2,id);
  if(committed) {
   foreach(var candidate in new[]{(1L,id),(2L,new string('b',64))}) {
    bool rejected=false; try { InstallTransaction.CheckSequence(root,candidate.Item1,candidate.Item2); } catch(IOException) { rejected=true; }
    if(!rejected) throw new Exception("Sequence policy failed");
   }
   InstallTransaction.CheckSequence(root,3,id);
  }
  Console.WriteLine("PASS "+point);
 } finally { if(Directory.Exists(root))Directory.Delete(root,true); if(Directory.Exists(stage))Directory.Delete(stage,true); }
}
return 0;
