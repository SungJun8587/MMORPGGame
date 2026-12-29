using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows.Forms;
namespace Game.Tool;
internal class AssetManagerDialog : Form
{
    sealed record Asset(string Kind,string Name,int Hits,string Evidence,string Hash,long Bytes,string Status, int Width=0, int Height=0, string Alpha="", long RgbaBytes=0);
    readonly string root, data;
    readonly bool imagesOnly;
    readonly DataGridView grid = new() { Dock=DockStyle.Fill, ReadOnly=true, AutoGenerateColumns=true, AllowUserToAddRows=false, MultiSelect=true, SelectionMode=DataGridViewSelectionMode.FullRowSelect };
    readonly Label status = new() { Dock=DockStyle.Bottom, Height=48 };
    readonly TextBox filter = new() { Width=180 };
    readonly CheckBox large = new() { Text="16 MiB 이상 RGBA", AutoSize=true };
    readonly CheckBox candidates = new() { Text="미참조 후보만", AutoSize=true };
    readonly Button scan = new() { Text="검사", AutoSize=true };
    readonly Button export = new() { Text="JSON 저장", AutoSize=true };
    readonly Button rehearsal = new() { Text="제거 사전 검증", AutoSize=true };
    readonly ComboBox kind = new() { Width=135, DropDownStyle=ComboBoxStyle.DropDownList };
    readonly PictureBox imagePreview = new() { Dock=DockStyle.Fill, SizeMode=PictureBoxSizeMode.Zoom };
    readonly Label imageInfo = new() { Dock=DockStyle.Bottom, Height=65 };
    List<Asset> rows = new();
    int skipped;
    bool busy;
    string? lastOutputFolder;
    public AssetManagerDialog(string gameData, bool imagesOnly=false, bool dashboard=false)
    {
        this.imagesOnly=imagesOnly;
        data=Path.GetFullPath(gameData);
        if(!Directory.Exists(data)) throw new DirectoryNotFoundException(data);
        root=Directory.GetParent(data)?.FullName ?? throw new InvalidOperationException("Project root missing");
        Text=imagesOnly?"MMORPG Studio | Image Inventory":dashboard?"MMORPG Studio | Asset Audit Dashboard":"MMORPG Studio | Asset Manager"; Width=1200; Height=760;
        var bar=new FlowLayoutPanel { Dock=DockStyle.Top, Height=76 };
        var atlas=new Button { Text="Atlas 검사 / 등록", AutoSize=true };
        kind.Items.AddRange(new object[]{"전체","Image","Sprite","AtlasError","MissingImageCandidate","Duplicate","ImageError"}); kind.SelectedIndex=0;
        bar.Controls.AddRange(new Control[]{scan,filter,kind,candidates,large,export,rehearsal,atlas,OutputFolderButton.Create(() => lastOutputFolder)});
        var split=new SplitContainer { Dock=DockStyle.Fill, Width=1100, SplitterDistance=780 };
        split.Panel1.Controls.Add(grid); split.Panel2.Controls.Add(imagePreview); split.Panel2.Controls.Add(imageInfo);
        Controls.Add(split);
        kind.SelectedIndexChanged+=(_,_)=>RefreshRows(); grid.SelectionChanged+=(_,_)=>PreviewImage(); Controls.Add(status); Controls.Add(bar);
        scan.Click+=async (_,_)=>await RunScan();
        filter.TextChanged+=(_,_)=>RefreshRows(); candidates.CheckedChanged+=(_,_)=>RefreshRows(); large.CheckedChanged+=(_,_)=>RefreshRows();
        export.Click+=(_,_)=>SaveReport();
        rehearsal.Click+=async (_,_)=>await Rehearse();
        atlas.Click+=(_,_)=> { if(busy) return; using var dialog=new AssetInspector(data); dialog.ShowDialog(this); rows.Clear(); RefreshRows(); status.Text="Atlas 작업 후 재검사 필요"; };
        FormClosing+=(_,e)=> { if(busy) e.Cancel=true; };
        StudioTheme.Apply(this);
        if(dashboard||imagesOnly) Shown+=async (_,_)=>await RunScan();
    }
    static string Hash(string path) { using var stream=File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(stream)); }
    static string SafePath(string root,string relative)
    {
        if(Path.IsPathRooted(relative)) throw new IOException("Absolute path rejected");
        string full=Path.GetFullPath(Path.Combine(root,relative));
        if(!full.StartsWith(Path.TrimEndingDirectorySeparator(root)+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase)) throw new IOException("Path escape");
        for(string? p=full;p!=null;p=Path.GetDirectoryName(p))
            if((File.GetAttributes(p)&FileAttributes.ReparsePoint)!=0) throw new IOException("Reparse point: "+p);
        return full;
    }
    (List<Asset>,int) Inspect()
    {
        var result=new List<Asset>(); int errors=0;
        string maps=Game.MapCore.MapAssetPaths.Resolve(data);
        string atlasPath=SafePath(root,Path.GetRelativePath(root,Path.Combine(maps,"Atlas.json")));
        using var doc=JsonDocument.Parse(File.ReadAllText(atlasPath));
        var keys=doc.RootElement.GetProperty("Sprites").EnumerateObject().Select(p=>p.Name).ToArray();
        var audit=ProjectAssetAudit.Scan(root,keys);
        errors+=audit.Skipped;
        string image=doc.RootElement.GetProperty("Image").GetString() ?? throw new InvalidDataException("Atlas Image missing");
        string atlasImage=Path.GetFullPath(Path.Combine(maps,image));
        try { using var bitmap=new System.Drawing.Bitmap(SafePath(root,Path.GetRelativePath(root,atlasImage)));
            foreach(var p in doc.RootElement.GetProperty("Sprites").EnumerateObject()) {
                var v=p.Value; int x=v.GetProperty("X").GetInt32(), y=v.GetProperty("Y").GetInt32(), w=v.GetProperty("W").GetInt32(), h=v.GetProperty("H").GetInt32();
                if(x<0||y<0||w<=0||h<=0||(long)x+w>bitmap.Width||(long)y+h>bitmap.Height) { errors++; result.Add(new("AtlasError",p.Name,0,"Invalid rectangle","",0,"Invalid")); }
            }
        } catch(Exception ex) { errors++; result.Add(new("AtlasError",image,0,ex.Message,"",0,"Missing or invalid")); }
        foreach(var r in audit.Rows)
        {
            if(r.Kind=="MissingImageCandidate") { errors++; result.Add(new(r.Kind,r.Name,0,r.Evidence,"",0,"Missing literal candidate")); continue; }
            if(r.Kind!="Image") { result.Add(new(r.Kind,r.Name,r.Hits,r.Evidence,"",0,r.Hits==0?"Review only":"Referenced")); continue; }
            try {
                string path=SafePath(root,r.Name);
                bool protectedAtlas=string.Equals(path,atlasImage,StringComparison.OrdinalIgnoreCase);
                string hash=Hash(path);
                var info=new FileInfo(path);
                int width=0,height=0; string alpha="Unknown"; long rgba=0;
                try {
                    using var stream=File.OpenRead(path);
                    using var bitmap=System.Drawing.Image.FromStream(stream,false,true);
                    width=bitmap.Width; height=bitmap.Height;
                    rgba=checked((long)width*height*4);
                    alpha=System.Drawing.Image.IsAlphaPixelFormat(bitmap.PixelFormat)?"Alpha format":
                        bitmap.Palette.Entries.Any(c=>c.A<255)?"Palette alpha":"No alpha format";
                } catch(Exception ex) { errors++; result.Add(new("ImageError",r.Name,r.Hits,ex.Message,"",0,"Metadata unavailable")); }
                result.Add(new(r.Kind,r.Name,r.Hits,r.Evidence,hash,info.Length,protectedAtlas?"Protected atlas":r.Hits==0?"Review only":"Referenced",width,height,alpha,rgba));
            } catch(Exception ex) { errors++; result.Add(new(r.Kind,r.Name,r.Hits,ex.Message,"",0,"Unreadable")); }
        }
        var duplicates=result.Where(r=>r.Hash.Length>0).GroupBy(r=>r.Hash).Where(g=>g.Count()>1).Select(g=>g.Key).ToHashSet();
        return (result.Select(r=>duplicates.Contains(r.Hash)?r with { Status=r.Status+" / Duplicate" }:r).ToList(),errors);
    }
    void SetBusy(bool value) { busy=value; scan.Enabled=export.Enabled=rehearsal.Enabled=!value; }
    async Task RunScan()
    {
        SetBusy(true); rows.Clear(); RefreshRows(); status.Text="검사 중...";
        try { (rows,skipped)=await Task.Run(Inspect); RefreshRows(); status.Text=$"항목 {rows.Count} | 이미지 {rows.Count(r=>r.Kind=="Image")} | 중복 파일 {rows.Count(r=>r.Status.Contains("Duplicate"))} | RGBA 추정 {rows.Sum(r=>r.RgbaBytes)/1048576.0:N1} MiB | 검사 오류/제외 {skipped} | 동적 참조 미검사 — 삭제 승인 없음"; }
        catch(Exception ex) { status.Text=ex.Message; }
        finally { SetBusy(false); }
    }
    void RefreshRows() => grid.DataSource=rows.Where(r=>(!imagesOnly||r.Kind=="Image"||r.Kind=="ImageError")&&(!large.Checked||r.RgbaBytes>=16L*1024*1024)&&(!candidates.Checked||r.Status.StartsWith("Review only"))&&(kind.SelectedIndex<=0 || (kind.SelectedIndex==5?r.Status.Contains("Duplicate"):r.Kind==kind.Text))&&r.Name.Contains(filter.Text,StringComparison.OrdinalIgnoreCase)).ToList();
    void PreviewImage()
    {
        var old=imagePreview.Image; imagePreview.Image=null; old?.Dispose(); imageInfo.Text="";
        if(grid.CurrentRow?.DataBoundItem is not Asset a) return;
        imageInfo.Text=a.Name+Environment.NewLine+a.Status;
        if(a.Kind!="Image") return;
        try {
            using var stream=File.OpenRead(SafePath(root,a.Name));
            using var source=System.Drawing.Image.FromStream(stream);
            double ratio=Math.Min(1,1024.0/Math.Max(source.Width,source.Height));
            imagePreview.Image=new System.Drawing.Bitmap(source,Math.Max(1,(int)(source.Width*ratio)),Math.Max(1,(int)(source.Height*ratio)));
            imageInfo.Text+=$" | {source.Width} × {source.Height} | {a.Bytes:N0} bytes | {a.Alpha} | RGBA {a.RgbaBytes/1048576.0:N2} MiB";
        } catch(Exception ex) { imageInfo.Text+=" | 미리보기 불가: "+ex.Message; }
    }
    protected override void Dispose(bool disposing) { if(disposing) { imagePreview.Image?.Dispose(); imagePreview.Image=null; } base.Dispose(disposing); }
    void SaveReport()
    {
        using var d=new SaveFileDialog { Filter="JSON|*.json", FileName="asset.review.json" };
        if(d.ShowDialog(this)!=DialogResult.OK) return;
        try { File.WriteAllText(d.FileName,JsonSerializer.Serialize(new { Root=root,Skipped=skipped,DeletionApproved=false,DynamicReferencesVerified=false, RgbaEstimateIncludesMipmaps=false,Rows=rows },new JsonSerializerOptions { WriteIndented=true })); lastOutputFolder=Path.GetDirectoryName(Path.GetFullPath(d.FileName)); }
        catch(Exception ex) { status.Text=ex.Message; }
    }
    async Task Rehearse()
    {
        var selected=grid.SelectedRows.Cast<DataGridViewRow>().Select(r=>r.DataBoundItem).OfType<Asset>().ToArray();
        if(selected.Length==0||selected.Any(r=>r.Kind!="Image"||!r.Status.StartsWith("Review only")||r.Hash.Length==0)) { status.Text="이미지 미참조 후보를 선택하세요."; return; }
        using var d=new FolderBrowserDialog { Description="프로젝트 외부의 백업 출력 폴더 선택" };
        if(d.ShowDialog(this)!=DialogResult.OK) return;
        string destination=Path.GetFullPath(d.SelectedPath);
        SetBusy(true);
        try {
            string output=await Task.Run(()=> {
                if(destination.Equals(root,StringComparison.OrdinalIgnoreCase)||destination.StartsWith(Path.TrimEndingDirectorySeparator(root)+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase)) throw new IOException("프로젝트 외부 폴더 필요");
                for(string? p=destination;p!=null;p=Path.GetDirectoryName(p)) if((File.GetAttributes(p)&FileAttributes.ReparsePoint)!=0) throw new IOException("Reparse point");
                var (fresh,errors)=Inspect();
                if(errors!=0) throw new IOException("Incomplete audit");
                foreach(var item in selected) {
                    var current=fresh.SingleOrDefault(r=>r.Kind=="Image"&&r.Name==item.Name);
                    if(current==null||!current.Status.StartsWith("Review only")||current.Hash!=item.Hash)
                        throw new IOException("Candidate changed: "+item.Name);
                    SafePath(root,item.Name);
                }
                string folder=Path.Combine(destination,"GT20_AssetRehearsal_"+Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(folder);
                foreach(var item in selected) {
                    string source=SafePath(root,item.Name);
                    string backup=Path.Combine(folder,"Backup",item.Name);
                    Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                    File.Copy(source,backup,false);
                    if(Hash(backup)!=item.Hash||Hash(source)!=item.Hash) throw new IOException("Hash mismatch: "+item.Name);
                }
                foreach(var item in selected)
                    if(Hash(SafePath(root,item.Name))!=item.Hash) throw new IOException("Source changed: "+item.Name);
                File.WriteAllText(Path.Combine(folder,"rehearsal.json"),JsonSerializer.Serialize(new { Assets=selected.Select(r=>new { Asset=r.Name,Sha256=r.Hash }),BackupVerified=true,DeletionApproved=false,SourceRemoved=false,DynamicReferencesVerified=false },new JsonSerializerOptions { WriteIndented=true }));
                return folder;
            });
            lastOutputFolder=output;
            status.Text="백업 사전 검증 완료 (원본 삭제 없음): "+output;
        } catch(Exception ex) { status.Text=ex.Message; }
        finally { SetBusy(false); }
    }
}
