using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using System.Windows.Forms;
using Game.MapCore;
using System.Drawing;
namespace Game.Tool;
internal sealed class WorldAuditDialog : Form
{
    readonly string root;
    readonly DataGridView grid = new() { Dock=DockStyle.Fill, ReadOnly=true, AllowUserToAddRows=false, AutoSizeColumnsMode=DataGridViewAutoSizeColumnsMode.Fill };
    readonly Button scan = new() { Text="통합 검사", AutoSize=true };
    readonly Button save = new() { Text="보고서 저장", AutoSize=true, Enabled=false };
    readonly Label status = new() { AutoSize=true, Text="준비" };
    sealed record Issue(string Level,string File,string Message);
    List<Issue> result = new();
    public WorldAuditDialog(string root)
    {
        if(string.IsNullOrWhiteSpace(root)||!Directory.Exists(Path.Combine(root,"Maps")))throw new IOException("Select valid GameData first.");
        this.root=Path.GetFullPath(root); Text="World Audit | 통합 데이터 검증"; Width=1100; Height=700;
        var bar=new FlowLayoutPanel { Dock=DockStyle.Top, Height=48 }; bar.Controls.AddRange(new Control[]{scan,save,status});
        grid.Columns.Add("level","수준"); grid.Columns.Add("file","파일"); grid.Columns.Add("message","검사 결과"); grid.Columns[2].FillWeight=250;
        Controls.Add(grid); Controls.Add(bar); StudioTheme.Apply(this);
        scan.Click += async (_,_) => { scan.Enabled=false; save.Enabled=false; status.Text="검사 중..."; try { var rows=await Task.Run(()=>Audit(this.root)); if(IsDisposed)return; result=rows; grid.Rows.Clear(); foreach(var r in rows)grid.Rows.Add(r.Level,r.File,r.Message); status.Text=$"오류 {rows.Count(r=>r.Level=="ERROR")} / 경고 {rows.Count(r=>r.Level=="WARN")}"; save.Enabled=true; } catch(Exception ex) { if(!IsDisposed)status.Text=ex.Message; } finally { if(!IsDisposed)scan.Enabled=true; } };
        save.Click += (_,_) => { using var d=new SaveFileDialog { Filter="Text report|*.txt", FileName="WorldAudit.txt" }; if(d.ShowDialog(this)==DialogResult.OK)try { File.WriteAllLines(d.FileName,result.Select(r=>$"{r.Level}\t{r.File}\t{r.Message}"),new System.Text.UTF8Encoding(true)); } catch(Exception ex){MessageBox.Show(this,ex.Message);} };
    }
    static List<Issue> Audit(string root)
    {
        var issues=new List<Issue>(); var zones=new Dictionary<int,(double W,double H)>();
        void Add(string file,string message,string level="ERROR")=>issues.Add(new(level,file,message));
        JsonObject Read(string path)=>JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        double N(JsonNode? n,string key)=>n?[key] is JsonValue v && v.TryGetValue<double>(out var x)?x:double.NaN;
        string S(JsonNode? n,string key)=>n?[key]?.ToString()??"";
        bool Id(double n)=>double.IsFinite(n)&&n>0&&n<=int.MaxValue&&n==Math.Truncate(n);
        bool Inside(JsonNode? n,(double W,double H) b)=>N(n,"X")>=0&&N(n,"Y")>=0&&N(n,"X")<b.W&&N(n,"Y")<b.H;
        void Check(string file,Action action){try{action();}catch(Exception ex){Add(file,ex.Message);}}
        JsonArray Rows(string name)=>Read(Path.Combine(root,name+".json"))[name]!.AsArray();
        var sprites=new HashSet<string>(StringComparer.Ordinal); bool atlasReady=false;
        string assets=MapAssetPaths.Resolve(root);
        Check("Atlas.json",()=>{var a=AtlasFile.Load(Path.Combine(assets,"Atlas.json"),out var error); if(a==null)throw new InvalidDataException(error); var sizes=new List<(int,int)>(); foreach(var p in new[]{a.Image}.Concat(a.AdditionalImages)){using var img=Image.FromFile(Path.Combine(assets,p));sizes.Add((img.Width,img.Height));} var bad=a.ValidatePages(sizes); if(bad!=null)Add("Atlas.json",bad); foreach(var p in Read(Path.Combine(assets,"Atlas.json"))["Sprites"]!.AsObject())sprites.Add(p.Key); atlasReady=true;});
        var files=Directory.GetFiles(Path.Combine(root,"Maps"),"*.map.json"); if(files.Length==0)Add("Maps","맵 파일 없음");
        foreach(var path in files) Check(path,()=>{var m=Read(path); double z=N(m,"ZoneId"),w=N(m,"WorldWidth"),h=N(m,"WorldHeight"); if(!Id(z)||!double.IsFinite(w)||!double.IsFinite(h)||w<=0||h<=0){Add(path,"잘못된 존 ID 또는 월드 크기");return;} if(!zones.TryAdd((int)z,(w,h)))Add(path,"중복 ZoneId"); var templates=m["Templates"]!.AsObject(); foreach(var t in m["TileDefs"]!.AsArray()){var s=S(t,"Sprite");if(atlasReady&&s.Length>0&&!sprites.Contains(s))Add(path,"누락 타일 Sprite: "+s);} foreach(var o in m["Objects"]!.AsArray()){var key=S(o,"Template");if(!templates.TryGetPropertyValue(key,out var t)||t==null)Add(path,"누락 Template: "+key);else if(atlasReady&&!sprites.Contains(S(t,"Sprite")))Add(path,"누락 Object Sprite: "+key);if(!Inside(o,(w,h)))Add(path,"월드 밖 Object: "+key,"WARN");} });
        var monsters=new HashSet<double>(); bool monsterReady=false;
        foreach(var name in new[]{"Monster","Npc","Spawn","Block"}) Check(name+".json",()=>{var ids=new HashSet<double>();foreach(var n in Rows(name)){if(name=="Monster"||name=="Npc"){var id=N(n,"Id");if(!Id(id)||!ids.Add(id))Add(name,"잘못되거나 중복된 ID: "+id);if(name=="Monster"){if(Id(id))monsters.Add(id);continue;}} var z=N(n,"ZoneId");if(!Id(z)||!zones.TryGetValue((int)z,out var b)){Add(name,"검증 가능한 맵 없음: ZoneId="+z,"WARN");}else if(name!="Block"&&!Inside(n,b))Add(name,"월드 밖 좌표: ZoneId="+z+" X="+N(n,"X")+" Y="+N(n,"Y"));if(name=="Spawn"&&((monsterReady&&!monsters.Contains(N(n,"MonsterId")))||!Id(N(n,"Count"))||!double.IsFinite(N(n,"Radius"))||N(n,"Radius")<0))Add(name,"잘못된 스폰: "+S(n,"MonsterId"));if(name=="Block"&&!(S(n,"Type")=="Circle"?N(n,"R")>0:S(n,"Type")=="Rect"&&N(n,"W")>0&&N(n,"H")>0))Add(name,"잘못된 충돌 형상");} if(name=="Monster")monsterReady=true;});
        if(zones.ContainsKey(1))Check("Zone1/Ground",()=>{var ground=Path.Combine(assets,"Zone1","Ground");foreach(var layer in LandscapeCatalog.Load(ground).Layers){var dir=LandscapeCatalog.DirectoryFor(ground,layer);var region=LandscapeRegion.Load(dir);for(int i=0;i<region.Count;i++){var p=region.ChunkPath(dir,i);Check(p,()=>{using var img=Image.FromFile(p);if(!region.ValidSize(i,img.Width,img.Height))Add(p,"청크 해상도 불일치");});}}});
        Add("Summary",$"맵 {files.Length}개 검사. 런타임, 이동 가능성, Excel 동기화는 미검증.","INFO"); return issues;
    }
}
