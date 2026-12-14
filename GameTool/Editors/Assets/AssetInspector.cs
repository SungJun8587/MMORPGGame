using System;
using System.IO;
using System.Drawing;
using System.Linq;
using System.Collections.Generic;
using System.Text.Json;
using System.Windows.Forms;
using System.Threading.Tasks;
namespace Game.Tool;
internal sealed class AssetInspector : Form
{
    sealed record Entry(string Key, Rectangle Rect, int References, bool Valid);
    readonly string root;
    readonly ListBox list = new() { Dock=DockStyle.Left, Width=340 };
    readonly PictureBox preview = new() { Dock=DockStyle.Fill, SizeMode=PictureBoxSizeMode.Zoom };
    readonly Label status = new() { Dock=DockStyle.Bottom, Height=55 };
    readonly TextBox filter = new() { Width=220 };
    readonly CheckBox candidates = new() { Text="미참조 후보만", AutoSize=true };
    readonly CheckBox overview = new() { Text="전체 Atlas 영역", AutoSize=true };
    List<Entry> entries = new(); Bitmap? atlas;
    public AssetInspector(string data) {
        root=Path.GetFullPath(data); Text="GameTool | Atlas 검사"; Width=1050; Height=700;
        var bar=new FlowLayoutPanel { Dock=DockStyle.Top, Height=76 };
        var scan=new Button { Text="검사", AutoSize=true }; var export=new Button { Text="CSV 저장", AutoSize=true };
        var projectAudit=new Button { Text="전체 프로젝트 검사", AutoSize=true };
        var repack=new Button { Text="PNG 등록/교체", AutoSize=true };
        bar.Controls.AddRange(new Control[]{scan,filter,candidates,overview,export,projectAudit,repack});
        repack.Click+=async (_,_)=> { repack.Enabled=false; try { await Repack(); } catch(Exception ex) { if(!IsDisposed) MessageBox.Show(this,ex.Message); } finally { if(!IsDisposed) repack.Enabled=true; } };
        projectAudit.Click+=async (_,_)=> { projectAudit.Enabled=false; try { await AuditProject(); } catch(Exception ex) { if(!IsDisposed) status.Text=ex.Message; } finally { if(!IsDisposed) projectAudit.Enabled=true; } };
        Controls.Add(preview); Controls.Add(list); Controls.Add(status); Controls.Add(bar);
        scan.Click+=async (_,_)=> { scan.Enabled=false; try { await Scan(); } catch(Exception ex) { status.Text=ex.Message; } finally { if(!IsDisposed) scan.Enabled=true; } };
        filter.TextChanged+=(_,_)=>RefreshList(); candidates.CheckedChanged+=(_,_)=>RefreshList();
        overview.CheckedChanged+=(_,_)=>ShowEntry();
        list.SelectedIndexChanged+=(_,_)=>ShowEntry(); export.Click+=(_,_)=>Export();
        Shown+=(_,_)=>scan.PerformClick();
    }
    async Task Scan() {
        var result=await Task.Run(()=> {
            string maps=Game.MapCore.MapAssetPaths.Resolve(root); using var doc=JsonDocument.Parse(File.ReadAllText(Path.Combine(maps,"Atlas.json")));
            string image=doc.RootElement.GetProperty("Image").GetString() ?? throw new InvalidDataException("Image missing");
            if(Path.GetFileName(image)!=image) throw new InvalidDataException("Unsupported atlas path");
            using var source=new Bitmap(Path.Combine(maps,image));
            var refs=new Dictionary<string,int>(StringComparer.Ordinal); int files=0;
            void Visit(JsonElement e) { if(e.ValueKind==JsonValueKind.Object) { foreach(var p in e.EnumerateObject()) Visit(p.Value); } else if(e.ValueKind==JsonValueKind.Array) { foreach(var v in e.EnumerateArray()) Visit(v); } else if(e.ValueKind==JsonValueKind.String) { var k=e.GetString()!; refs[k]=refs.GetValueOrDefault(k)+1; } }
            foreach(var path in Directory.EnumerateFiles(maps,"*.map.json")) { if(path.EndsWith(".tmp.map.json",StringComparison.OrdinalIgnoreCase)) continue; using var m=JsonDocument.Parse(File.ReadAllText(path)); Visit(m.RootElement); files++; }
            var rows=new List<Entry>();
            foreach(var p in doc.RootElement.GetProperty("Sprites").EnumerateObject()) { var v=p.Value; var r=new Rectangle(v.GetProperty("X").GetInt32(),v.GetProperty("Y").GetInt32(),v.GetProperty("W").GetInt32(),v.GetProperty("H").GetInt32()); bool valid=r.X>=0&&r.Y>=0&&r.Width>0&&r.Height>0&&(long)r.X+r.Width<=source.Width&&(long)r.Y+r.Height<=source.Height; rows.Add(new Entry(p.Name,r,refs.GetValueOrDefault(p.Name),valid)); }
            return (Rows:rows,Image:new Bitmap(source),Files:files);
        });
        if(IsDisposed) { result.Image.Dispose(); return; }
        preview.Image?.Dispose(); preview.Image=null; atlas?.Dispose(); atlas=result.Image; entries=result.Rows.OrderBy(e=>e.Key).ToList(); RefreshList(); ShowEntry();
        status.Text=$"맵 {result.Files}개 | Sprite {entries.Count}개 | 미참조 후보 {entries.Count(e=>e.References==0)}개 | 잘못된 영역 {entries.Count(e=>!e.Valid)}개 (삭제 금지: 동적 참조 미검사)";
    }
    async Task AuditProject() {
        if(entries.Count==0) { status.Text="먼저 아틀라스를 검사하세요."; return; }
        using var folder=new FolderBrowserDialog { Description="GameViewer, GameTool, GameData가 포함된 Game 폴더 선택", SelectedPath=Directory.GetParent(root)?.FullName ?? root };
        if(folder.ShowDialog(this)!=DialogResult.OK) return;
        string project=folder.SelectedPath; var keys=entries.Select(e=>e.Key).ToArray();
        status.Text="전체 프로젝트 검사 중...";
        var result=await Task.Run(()=>ProjectAssetAudit.Scan(project,keys));
        if(IsDisposed) return;
        using var window=new Form { Text="전체 리소스 참조 검사 (삭제 금지)", Width=1150, Height=700 };
        var grid=new DataGridView { Dock=DockStyle.Fill, ReadOnly=true, AutoGenerateColumns=true, AllowUserToAddRows=false, DataSource=result.Rows.OrderBy(r=>r.Hits).ToList() };
        var info=new Label { Dock=DockStyle.Top, Height=45, Text=$"텍스트 {result.TextFiles}개 | 누락/제외 {result.Skipped} | 미참조 후보 {result.Rows.Count(r=>r.Hits==0)} | 동적 이름·바이너리 미검사" };
        var save=new Button { Dock=DockStyle.Bottom, Text="CSV 저장" };
        save.Click+=(_,_)=> { using var d=new SaveFileDialog { Filter="CSV|*.csv", FileName="ProjectAssetAudit.csv" }; if(d.ShowDialog(window)!=DialogResult.OK) return; try { string Q(string v)=>"\""+v.Replace("\"","\"\"")+"\""; File.WriteAllLines(d.FileName,new[]{"Kind,Name,LiteralHits,Evidence"}.Concat(result.Rows.Select(r=>$"{Q(r.Kind)},{Q(r.Name)},{r.Hits},{Q(r.Evidence)}")),new System.Text.UTF8Encoding(true)); } catch(Exception ex) { MessageBox.Show(window,ex.Message); } };
        window.Controls.Add(grid); window.Controls.Add(info); window.Controls.Add(save); window.ShowDialog(this);
        status.Text="전체 프로젝트 검사 완료 (삭제하지 않음)";
    }
    async Task Repack() {
        using var dialog=new Form { Text="Sprite 등록 / 교체", Width=450, Height=150, StartPosition=FormStartPosition.CenterParent };
        var name=new TextBox { Dock=DockStyle.Top, Text=list.SelectedItem as string ?? "" };
        var ok=new Button { Dock=DockStyle.Bottom, Text="PNG 선택", DialogResult=DialogResult.OK };
        dialog.Controls.Add(name); dialog.Controls.Add(ok); dialog.AcceptButton=ok;
        if(dialog.ShowDialog(this)!=DialogResult.OK) return;
        string key=name.Text.Trim();
        using var image=new OpenFileDialog { Filter="PNG|*.png" }; if(image.ShowDialog(this)!=DialogResult.OK) return;
        using var folder=new FolderBrowserDialog { Description="별도 출력 폴더 선택 (원본 변경 없음)" }; if(folder.ShowDialog(this)!=DialogResult.OK) return;
        string png=image.FileName, output=folder.SelectedPath;
        status.Text="아틀라스 재구성 중...";
        await Task.Run(()=>AtlasRepack.Build(Game.MapCore.MapAssetPaths.Resolve(root),key,png,output));
        if(!IsDisposed) status.Text="출력 완료: "+output+" (게임 종료 후 두 파일을 함께 교체)";
    }
    void RefreshList() { list.BeginUpdate(); list.Items.Clear(); foreach(var e in entries.Where(e=>(!candidates.Checked||e.References==0)&&e.Key.Contains(filter.Text,StringComparison.OrdinalIgnoreCase))) list.Items.Add(e.Key); list.EndUpdate(); }
    void ShowEntry() { preview.Image?.Dispose(); preview.Image=null; if(atlas==null) return; if(overview.Checked) { double k=Math.Min(1,2048.0/Math.Max(atlas.Width,atlas.Height)); var b=new Bitmap(atlas,Math.Max(1,(int)(atlas.Width*k)),Math.Max(1,(int)(atlas.Height*k))); using(var g=Graphics.FromImage(b)) { foreach(var row in entries.Where(v=>v.Valid)) g.DrawRectangle(row.Key==(list.SelectedItem as string)?Pens.Yellow:Pens.Cyan,(float)(row.Rect.X*k),(float)(row.Rect.Y*k),(float)(row.Rect.Width*k),(float)(row.Rect.Height*k)); } preview.Image=b; return; } if(list.SelectedItem is not string key) return; var e=entries.First(v=>v.Key==key); if(e.Valid) preview.Image=atlas.Clone(e.Rect,System.Drawing.Imaging.PixelFormat.Format32bppArgb); status.Text=$"{e.Key} | {e.Rect.Width}×{e.Rect.Height} | 맵 문자열 참조 {e.References} | 영역 {(e.Valid?"정상":"오류")}"; }
    void Export() { using var d=new SaveFileDialog { Filter="CSV|*.csv", FileName="AtlasAudit.csv" }; if(d.ShowDialog(this)!=DialogResult.OK) return; try { string Q(string s)=>"\""+s.Replace("\"","\"\"")+"\""; File.WriteAllLines(d.FileName,new[]{"Sprite,X,Y,W,H,MapStringReferences,Valid"}.Concat(entries.Select(e=>$"{Q(e.Key)},{e.Rect.X},{e.Rect.Y},{e.Rect.Width},{e.Rect.Height},{e.References},{e.Valid}")),new System.Text.UTF8Encoding(true)); } catch(Exception ex) { MessageBox.Show(this,ex.Message); } }
    protected override void Dispose(bool disposing) { if(disposing) { preview.Image?.Dispose(); preview.Image=null; atlas?.Dispose(); } base.Dispose(disposing); }
}
