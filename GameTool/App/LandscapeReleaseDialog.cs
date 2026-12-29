using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Drawing;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows.Forms;
using Game.MapCore;
namespace Game.Tool;
internal sealed class LandscapeReleaseDialog : Form
{
    readonly string root;
    readonly TextBox log = new() { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, Dock = DockStyle.Fill };
    readonly FlowLayoutPanel bar = new() { Dock = DockStyle.Top, Height = 45 };
    bool busy;
    string? lastOutputFolder;
    public LandscapeReleaseDialog(string data)
    {
        root = Path.Combine(MapAssetPaths.Resolve(data), "Zone1", "Ground");
        Text = "Zone1 경관 백업 / 배포 검증"; Width = 1000; Height = 650;
        Controls.Add(log); Controls.Add(bar);
        Add("통합 검사", () => Audit());
        Add("백업 비교 / 복구", () => Backup());
        Add("변경 PNG 패치 ZIP", () => Export());
        bar.Controls.Add(OutputFolderButton.Create(() => lastOutputFolder));
        FormClosing += (_, e) => { if (busy) e.Cancel = true; };
    }
    void Add(string title, Func<Task> action)
    {
        var b = new Button { Text = title, AutoSize = true };
        b.Click += async (_, _) => { if (busy) return; busy = true; bar.Enabled = false;
            try { await action(); } catch (Exception ex) { log.AppendText(Environment.NewLine + ex.Message); }
            finally { busy = false; bar.Enabled = true; } };
        bar.Controls.Add(b);
    }
    static string Hash(string path) { using var s = File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(s)); }
    static void Plain(string path) { if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new IOException("Linked path: " + path); }
    static Dictionary<string,string> Verify(string dir)
    {
        Plain(dir);
        string lp = Path.Combine(dir,"Landscape.json"), mp = Path.Combine(dir,"BuildManifest.json");
        Plain(lp); Plain(mp);
        var r = LandscapeRegion.Load(dir); r.Validate();
        var m = JsonSerializer.Deserialize<LandscapeCompiler.BuildManifest>(File.ReadAllText(mp)) ?? throw new InvalidDataException("Invalid manifest");
        if (m.Version != 1 || m.X != r.X || m.Y != r.Y || m.Width != r.Width || m.Height != r.Height || m.Ppu != r.PixelsPerUnit || m.Chunks == null) throw new InvalidDataException("Manifest geometry mismatch");
        var files = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase) { ["Landscape.json"] = Hash(lp), ["BuildManifest.json"] = Hash(mp) };
        string lod = Path.Combine(dir,"LOD"); Plain(lod);
        for(int i=0;i<r.Count;i++)
        {
            if(r.IsEmptyChunk(i)) { if(m.Chunks.ContainsKey(i)) throw new InvalidDataException("Empty chunk record mismatch"); continue; }
            if(!m.Chunks.TryGetValue(i,out var c) || c == null) throw new InvalidDataException("Missing chunk record " + i);
            string name = Path.GetFileName(r.ChunkPath(dir,i));
            foreach(var item in new[] { (name,c.Full), ("LOD/"+name,c.Lod) })
            {
                string p = Path.Combine(dir,item.Item1); Plain(p);
                string hash = Hash(p); if(hash != item.Item2) throw new InvalidDataException("SHA-256 mismatch: " + p);
                files.Add(item.Item1,hash);
            }
        }
        if(m.Chunks.Keys.Any(i=>i<0 || i>=r.Count)) throw new InvalidDataException("Invalid chunk index");
        foreach(string p in Directory.GetFileSystemEntries(dir)) { Plain(p); if(p==lod && Directory.Exists(p)) continue; if(!File.Exists(p)||!files.ContainsKey(Path.GetFileName(p))) throw new IOException("Unexpected entry: "+p); }
        foreach(string p in Directory.GetFileSystemEntries(lod)) { Plain(p); if(!File.Exists(p)||!files.ContainsKey("LOD/"+Path.GetFileName(p))) throw new IOException("Unexpected LOD entry: "+p); }
        var audit=LandscapeSeamAudit.Inspect(dir); if(audit.Errors.Count!=0) throw new InvalidDataException(string.Join(Environment.NewLine,audit.Errors));
        return files;
    }
    async Task Audit()
    {
        log.Text = "검사 중...";
        log.Text = await Task.Run(() => { var lines=new List<string>(); ChunkIntegrityAudit.Scan(root,(p,m,s)=>lines.Add($"[{s}] {p}: {m}"));
            foreach(var layer in LandscapeCatalog.Load(root).Layers) { string dir=LandscapeCatalog.DirectoryFor(root,layer); try { var a=LandscapeSeamAudit.Inspect(dir); lines.Add($"{dir}: 경계 검토 {a.Edges.Count(e=>e.Review)}"); lines.AddRange(a.Errors); if(File.Exists(Path.Combine(dir,"BuildManifest.json"))) { Verify(dir); lines.Add("SHA-256 OK: "+dir); } } catch(Exception ex) { lines.Add("ERROR: "+ex.Message); } } return string.Join(Environment.NewLine,lines); });
    }
    string? Pick(string description)
    {
        using var d=new FolderBrowserDialog { Description=description, SelectedPath=root, ShowNewFolderButton=false };
        return d.ShowDialog(this)==DialogResult.OK ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(d.SelectedPath)) : null;
    }
    (string target,string backup)? Pair()
    {
        var target=Pick("현재 컴파일러 출력 폴더"); if(target==null)return null;
        var backup=Pick("이전 .backup- 폴더"); if(backup==null)return null;
        if(!string.Equals(Path.GetDirectoryName(target),Path.GetDirectoryName(backup),StringComparison.OrdinalIgnoreCase)||!backup.StartsWith(target+".backup-",StringComparison.OrdinalIgnoreCase)) throw new IOException("Select a sibling compiler backup.");
        return (target,backup);
    }
    async Task Backup()
    {
        var pair=Pair(); if(pair==null)return; var (target,backup)=pair.Value;
        log.Text=await Task.Run(()=> { var a=Verify(target); var b=Verify(backup); return $"현재 {a.Count} files / 백업 {b.Count} files\r\n변경 또는 추가: {b.Count(p=>!a.TryGetValue(p.Key,out var h)||h!=p.Value)}\r\n제거: {a.Keys.Count(k=>!b.ContainsKey(k))}\r\n{backup}"; });
        if(MessageBox.Show(this,"검증된 백업을 복구하시겠습니까? 현재 출력은 별도 백업으로 보존됩니다.",Text,MessageBoxButtons.YesNo)!=DialogResult.Yes)return;
        log.AppendText(await Task.Run(()=> { Verify(target); Verify(backup); string saved=target+".backup-"+Guid.NewGuid().ToString("N"); Directory.Move(target,saved); try { Directory.Move(backup,target); } catch { if(!Directory.Exists(target))Directory.Move(saved,target); throw; } return "\r\n복구 완료. 이전 출력: "+saved; }));
        lastOutputFolder=target;
    }
    async Task Export()
    {
        var pair=Pair(); if(pair==null)return; var (target,backup)=pair.Value;
        using var d=new SaveFileDialog { Filter="ZIP|*.zip", FileName="LandscapeDelta.zip", OverwritePrompt=true }; if(d.ShowDialog(this)!=DialogResult.OK)return;
        string output=Path.GetFullPath(d.FileName);
        if(output.StartsWith(target+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase)||output.StartsWith(backup+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))throw new IOException("Save outside build folders.");
        log.Text=await Task.Run(()=> { var a=Verify(target); var b=Verify(backup); var changed=a.Where(p=>!b.TryGetValue(p.Key,out var h)||h!=p.Value).ToArray(); var removed=b.Keys.Where(k=>!a.ContainsKey(k)).ToArray();
            string temp=output+"."+Guid.NewGuid().ToString("N")+".tmp";
            try { using(var zip=ZipFile.Open(temp,ZipArchiveMode.Create)) { foreach(var p in changed) { string file=Path.Combine(target,p.Key); if(Hash(file)!=p.Value)throw new IOException("File changed: "+file); zip.CreateEntryFromFile(file,"Payload/"+p.Key); } var entry=zip.CreateEntry("Delta.json"); using var w=new StreamWriter(entry.Open()); w.Write(JsonSerializer.Serialize(new { Base=b, Target=a, Removed=removed },new JsonSerializerOptions{WriteIndented=true})); } File.Move(temp,output,true); } finally { if(File.Exists(temp))File.Delete(temp); }
            return $"ZIP: {output}\r\n변경 {changed.Length}, 제거 목록 {removed.Length}. 자동 적용되지 않습니다."; });
        lastOutputFolder=Path.GetDirectoryName(output);
    }
}
