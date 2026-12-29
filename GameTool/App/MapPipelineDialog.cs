using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows.Forms;
namespace Game.Tool;
internal sealed class MapPipelineDialog : Form
{
    readonly string root;
    readonly TextBox log = new() { Multiline=true, ReadOnly=true, Dock=DockStyle.Fill, ScrollBars=ScrollBars.Both };
    readonly Button run = new() { Text="Create staging / validate", Dock=DockStyle.Top, Height=40 };
    readonly Button backupOnly = new() { Text="GameData 백업만 생성", Dock=DockStyle.Top, Height=40 };
    readonly Button recover = new() { Text="Verify backup / export recovery copy", Dock=DockStyle.Top, Height=40 };
    bool busy;
    string? lastOutputFolder;
    public MapPipelineDialog(string data)
    {
        if(string.IsNullOrWhiteSpace(data)) throw new IOException("Select GameData first");
        root=Path.GetFullPath(data);
        if(!Directory.Exists(Path.Combine(root,"Maps")) || !File.Exists(Path.Combine(root,"Block.json"))) throw new IOException("Invalid GameData directory");
        Text="Map Pipeline / Safety Review"; Width=1000; Height=700;
        var openFolder=OutputFolderButton.Create(() => lastOutputFolder); openFolder.Dock=DockStyle.Top; openFolder.Height=40;
        Controls.Add(log); Controls.Add(openFolder); Controls.Add(backupOnly); Controls.Add(recover); Controls.Add(run);
        StudioTheme.Apply(this);
        run.Click += async (_,_) => await Execute(false);
        backupOnly.Click += async (_,_) => await Execute(false, true);
        recover.Click += async (_,_) => await Execute(true);
        FormClosing += (_,e) => { if(busy) e.Cancel=true; };
    }
    async Task Execute(bool recovery, bool onlyBackup = false)
    {
        if(busy)return;
        using var pick=new FolderBrowserDialog { Description=recovery?"Select backup folder containing manifest.json":"Select external staging destination" };
        if(pick.ShowDialog(this)!=DialogResult.OK)return;
        string selected=pick.SelectedPath, destination=selected;
        if(recovery) {
            using var target=new FolderBrowserDialog { Description="Select external recovery export destination" };
            if(target.ShowDialog(this)!=DialogResult.OK)return;
            destination=target.SelectedPath;
        }
        busy=true; run.Enabled=recover.Enabled=backupOnly.Enabled=false;
        try { var result=await Task.Run(()=>recovery?Export(selected,destination):onlyBackup?Backup(destination):Stage(destination)); log.Text=result.Message; lastOutputFolder=result.Folder; }
        catch(Exception ex){log.Text="FAILED: "+ex.Message;}
        finally {busy=false;run.Enabled=recover.Enabled=backupOnly.Enabled=true;}
    }
    public sealed record Entry(string Path,long Size,string Sha256);
    static string Hash(string path) { using var s=File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(s)); }
    static string Safe(string parent,string relative)
    {
        if(Path.IsPathRooted(relative))throw new IOException("Rooted manifest path");
        string p=Path.GetFullPath(Path.Combine(parent,relative));
        if(!p.StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(parent))+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))
            throw new IOException("Path escapes root");
        return p;
    }
    static void NoLinks(string path)
    {
        for(var d=new DirectoryInfo(path);d!=null;d=d.Parent)
            if((d.Attributes&FileAttributes.ReparsePoint)!=0)throw new IOException("Reparse point: "+d.FullName);
    }
    static IEnumerable<string> Files(string dir)
    {
        NoLinks(dir);
        foreach(string f in Directory.EnumerateFiles(dir)){
            if((File.GetAttributes(f)&FileAttributes.ReparsePoint)!=0)throw new IOException("Linked file: "+f);
            yield return f;
        }
        foreach(string sub in Directory.EnumerateDirectories(dir))foreach(string f in Files(sub))yield return f;
    }
    static bool Inside(string child,string parent)
    {
        child=Path.TrimEndingDirectorySeparator(Path.GetFullPath(child));
        parent=Path.TrimEndingDirectorySeparator(Path.GetFullPath(parent));
        return child.Equals(parent,StringComparison.OrdinalIgnoreCase)||child.StartsWith(parent+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase);
    }
    string NewFolder(string parent,string prefix)
    {
        NoLinks(parent);
        if(Inside(parent,root))throw new IOException("Destination must be outside live GameData");
        string dir=Path.Combine(parent,prefix+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir); return dir;
    }
    static Entry[] Snapshot(string dir)=>Files(dir).Select(f=>new Entry(Path.GetRelativePath(dir,f),new FileInfo(f).Length,Hash(f))).OrderBy(e=>e.Path,StringComparer.Ordinal).ToArray();
    static void Copy(string source,string target,Entry[] entries)
    {
        foreach(var e in entries){
            string from=Safe(source,e.Path),to=Safe(target,e.Path);
            NoLinks(Path.GetDirectoryName(from)!);
            if((File.GetAttributes(from)&FileAttributes.ReparsePoint)!=0)throw new IOException("Linked source");
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Copy(from,to,false);
            if(new FileInfo(to).Length!=e.Size||Hash(to)!=e.Sha256)throw new IOException("Copy verification failed: "+e.Path);
        }
    }
    static void Verify(string dir,Entry[] expected)
    {
        if(!Snapshot(dir).SequenceEqual(expected))throw new IOException("Snapshot mismatch: "+dir);
    }
    (string Message, string Folder) Backup(string destination)
    {
        string job=NewFolder(destination,"GameData_Backup_");
        string backup=Path.Combine(job,"Backup"); Directory.CreateDirectory(backup);
        var entries=Snapshot(root); if(entries.Length==0)throw new IOException("Empty GameData snapshot");
        Copy(root,backup,entries); Verify(root,entries); Verify(backup,entries);
        File.WriteAllText(Path.Combine(job,"manifest.json"),JsonSerializer.Serialize(entries,new JsonSerializerOptions{WriteIndented=true}));
        return ("Verified backup: "+job+"\r\nNo live files modified.", job);
    }
    (string Message, string Folder) Stage(string destination)
    {
        string job=NewFolder(destination,"GT20_Review_");
        string backup=Path.Combine(job,"Backup"), staging=Path.Combine(job,"Staging");
        Directory.CreateDirectory(backup);Directory.CreateDirectory(staging);
        var entries=Snapshot(root);
        if(entries.Length==0)throw new IOException("Empty GameData snapshot");
        Copy(root,backup,entries); Verify(root,entries); Verify(backup,entries);
        File.WriteAllText(Path.Combine(job,"manifest.json"),JsonSerializer.Serialize(entries,new JsonSerializerOptions{WriteIndented=true}));
        Copy(backup,staging,entries);Verify(staging,entries);
        string result;
        try { WorldValidation.Check(root,staging); Verify(root,entries); result="PASS: existing Zone1 WorldValidation"; }
        catch(Exception ex){result="FAILED: "+ex.Message;}
        Verify(backup,entries);
        Verify(root,entries);
        var staged=Snapshot(staging);
        File.WriteAllText(Path.Combine(job,"staging.manifest.json"),JsonSerializer.Serialize(staged,new JsonSerializerOptions{WriteIndented=true}));
        File.WriteAllText(Path.Combine(job,"review.json"),JsonSerializer.Serialize(new {
            ValidationPassed=result.StartsWith("PASS:",StringComparison.Ordinal),
            ValidationScope="Existing Zone1 validator; external atlas assets may be read from source",
            BackupVerified=true, StagingSnapshotRecorded=true, RegistrationApproved=false,
            DeploymentApproved=false, RuntimeVerified=false, Result=result
        },new JsonSerializerOptions{WriteIndented=true}));
        File.WriteAllText(Path.Combine(job,"review.txt"),result+"\nRegistrationApproved=false\nDeploymentApproved=false");
        return (job+"\r\n"+result+"\r\nBackup verified. No live files modified. Registration blocked.", job);
    }
    (string Message, string Folder) Export(string job,string destination)
    {
        NoLinks(job);
        string backup=Path.Combine(job,"Backup");
        string manifest=Path.Combine(job,"manifest.json");
        if((File.GetAttributes(manifest)&FileAttributes.ReparsePoint)!=0)throw new IOException("Linked manifest");
        var entries=JsonSerializer.Deserialize<Entry[]>(File.ReadAllText(manifest))??throw new IOException("Missing manifest");
        if(entries.Length==0)throw new IOException("Empty manifest");
        var paths=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var e in entries){
            if(e==null || string.IsNullOrWhiteSpace(e.Path) || e.Path.Contains(':') || e.Size<0 || e.Sha256==null || e.Sha256.Length!=64 || !e.Sha256.All(Uri.IsHexDigit))throw new IOException("Invalid manifest entry");
            if(!paths.Add(Safe(backup,e.Path)))throw new IOException("Duplicate manifest path");
        }
        Verify(backup,entries);
        if(Inside(destination,job))throw new IOException("Recovery destination must be outside backup job");
        string target=NewFolder(destination,"GT20_Recovery_");
        Copy(backup,target,entries);Verify(target,entries);
        return ("Verified recovery export: "+target+"\r\nLive restore not performed.", target);
    }
}
