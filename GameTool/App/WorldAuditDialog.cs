using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Text.Json;
using ClosedXML.Excel;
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
    internal sealed record Issue(string Level,string File,string Message);
    List<Issue> result = new();
    readonly ComboBox filter = new() { DropDownStyle=ComboBoxStyle.DropDownList, Width=100 };
    void RefreshRows() { grid.Rows.Clear(); foreach(var r in result.Where(r=>filter.SelectedIndex<=0 || r.Level==filter.SelectedItem?.ToString())) grid.Rows.Add(r.Level,r.File,r.Message); }
    public WorldAuditDialog(string root)
    {
        if(string.IsNullOrWhiteSpace(root)||!Directory.Exists(Path.Combine(root,"Maps")))throw new IOException("Select valid GameData first.");
        this.root=Path.GetFullPath(root); Text="World Audit | 통합 데이터 검증"; Width=1100; Height=700;
        var bar=new FlowLayoutPanel { Dock=DockStyle.Top, Height=48 }; filter.Items.AddRange(new object[]{"전체","ERROR","WARN","INFO"}); filter.SelectedIndex=0; bar.Controls.AddRange(new Control[]{scan,save,filter,status}); filter.SelectedIndexChanged+=(_,_)=>RefreshRows();
        grid.Columns.Add("level","수준"); grid.Columns.Add("file","파일"); grid.Columns.Add("message","검사 결과"); grid.Columns[2].FillWeight=250;
        Controls.Add(grid); Controls.Add(bar); StudioTheme.Apply(this);
        scan.Click += async (_,_) => { scan.Enabled=false; save.Enabled=false; status.Text="검사 중..."; try { var rows=await Task.Run(()=>Audit(this.root)); if(IsDisposed)return; result=rows; RefreshRows(); status.Text=$"오류 {rows.Count(r=>r.Level=="ERROR")} / 경고 {rows.Count(r=>r.Level=="WARN")}"; save.Enabled=true; } catch(Exception ex) { if(!IsDisposed)status.Text=ex.Message; } finally { if(!IsDisposed)scan.Enabled=true; } };
        save.Click += (_,_) => { using var d=new SaveFileDialog { Filter="Text report|*.txt|JSON report|*.json", FileName="WorldAudit.txt" }; if(d.ShowDialog(this)==DialogResult.OK)try { if(d.FilterIndex==2) File.WriteAllText(d.FileName,JsonSerializer.Serialize(new { Root=root, CheckedUtc=DateTime.UtcNow, Passed=!result.Any(r=>r.Level=="ERROR"), Issues=result },new JsonSerializerOptions{WriteIndented=true})); else File.WriteAllLines(d.FileName,result.Select(r=>$"{r.Level}\t{r.File}\t{r.Message}"),new System.Text.UTF8Encoding(true)); } catch(Exception ex){MessageBox.Show(this,ex.Message);} };
    }
    internal static List<Issue> Audit(string root)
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
        var files=Directory.GetFiles(Path.Combine(root,"Maps"),"*.map.json").Where(p=>!p.EndsWith(".tmp.map.json",StringComparison.OrdinalIgnoreCase)).ToArray(); if(files.Length==0)Add("Maps","맵 파일 없음");
        foreach(var path in files) Check(path,()=>{var m=Read(path); double z=N(m,"ZoneId"),w=N(m,"WorldWidth"),h=N(m,"WorldHeight"); if(!Id(z)||!double.IsFinite(w)||!double.IsFinite(h)||w<=0||h<=0){Add(path,"잘못된 존 ID 또는 월드 크기");return;} if(!zones.TryAdd((int)z,(w,h)))Add(path,"중복 ZoneId"); var loaded=MapIo.Load(path,out string mapError); if(loaded==null) Add(path,"MapIo: "+mapError); else { long cells=(long)loaded.Width*loaded.Height; if(cells<=0 || loaded.TileSize<=0 || loaded.Tiles.LongLength!=cells || loaded.Blocked.LongLength!=cells) Add(path,"타일/충돌 배열 규격 불일치"); var tileIds=loaded.TileDefs.Select(t=>(int)t.Id).ToHashSet(); if(tileIds.Count!=loaded.TileDefs.Count) Add(path,"중복 TileDef ID"); if(loaded.Tiles.Any(t=>!tileIds.Contains(t))) Add(path,"정의되지 않은 타일 ID"); }
        var layoutPath=path.Substring(0,path.Length-".map.json".Length)+".layout.json"; Check(layoutPath,()=>{var l=Read(layoutPath); if(N(l,"ZoneId")!=z || N(l,"WorldWidth")!=w || N(l,"WorldHeight")!=h) Add(layoutPath,"맵과 서버 레이아웃 불일치"); double x=N(l,"SpawnX"),y=N(l,"SpawnY"); if(!(x>=0&&y>=0&&x<w&&y<h)) Add(layoutPath,"시작 위치 범위 오류");}); var templates=m["Templates"]!.AsObject(); foreach(var t in m["TileDefs"]!.AsArray()){var s=S(t,"Sprite");if(atlasReady&&s.Length>0&&!sprites.Contains(s))Add(path,"누락 타일 Sprite: "+s);} foreach(var o in m["Objects"]!.AsArray()){var key=S(o,"Template");if(!templates.TryGetPropertyValue(key,out var t)||t==null)Add(path,"누락 Template: "+key);else if(atlasReady&&!sprites.Contains(S(t,"Sprite")))Add(path,"누락 Object Sprite: "+key);if(!Inside(o,(w,h)))Add(path,"월드 밖 Object: "+key,"WARN");} });
        var monsters=new HashSet<double>(); bool monsterReady=false;
        foreach(var name in new[]{"Monster","Npc","Spawn","Block"}) Check(name+".json",()=>{var ids=new HashSet<double>();foreach(var n in Rows(name)){if(name=="Monster"||name=="Npc"){var id=N(n,"Id");if(!Id(id)||!ids.Add(id))Add(name,"잘못되거나 중복된 ID: "+id);if(name=="Monster"){if(Id(id))monsters.Add(id); if(!Id(N(n,"Level"))) Add(name,"잘못된 몬스터 레벨: "+id);continue;}} var z=N(n,"ZoneId");if(!Id(z)||!zones.TryGetValue((int)z,out var b)){Add(name,"검증 가능한 맵 없음: ZoneId="+z,"WARN");}else if(name!="Block"&&!Inside(n,b))Add(name,"월드 밖 좌표: ZoneId="+z+" X="+N(n,"X")+" Y="+N(n,"Y"));if(name=="Spawn"&&((monsterReady&&!monsters.Contains(N(n,"MonsterId")))||!Id(N(n,"Count"))||!double.IsFinite(N(n,"Radius"))||N(n,"Radius")<0))Add(name,"잘못된 스폰: "+S(n,"MonsterId"));if(name=="Block"&&(!double.IsFinite(N(n,"X"))||!double.IsFinite(N(n,"Y")))) Add(name,"잘못된 충돌 좌표");if(name=="Block"&&!(S(n,"Type")=="Circle"?N(n,"R")>0:S(n,"Type")=="Rect"&&N(n,"W")>0&&N(n,"H")>0))Add(name,"잘못된 충돌 형상");} if(name=="Monster")monsterReady=true;});
        foreach(var zone in zones.Keys.OrderBy(z=>z)) Check($"Zone{zone}/Ground",()=>ChunkIntegrityAudit.Scan(Path.Combine(assets,$"Zone{zone}","Ground"), (file,message,level)=>Add(file,message,level)));
        Check("QuestObjective.json",()=>{var quests=Rows("Quest").Select(n=>N(n,"Id")).ToHashSet(); var npcs=Rows("Npc").Select(n=>N(n,"Id")).ToHashSet(); var spawned=Rows("Spawn").Select(n=>N(n,"MonsterId")).ToHashSet(); foreach(var n in Rows("QuestObjective")){var id=N(n,"QuestId"); var target=N(n,"TargetId"); if(!quests.Contains(id)) Add("QuestObjective.json","누락 Quest: "+id); if(S(n,"Kind")=="TalkNpc"&&!npcs.Contains(target)) Add("QuestObjective.json","누락 NPC: "+target); if(S(n,"Kind")=="Kill"&&target>0&&(!monsters.Contains(target)||!spawned.Contains(target))) Add("QuestObjective.json","몬스터 정의 또는 스폰 누락: "+target); }});
        Check("World.xlsx",()=>{using var book=new XLWorkbook(Path.Combine(root,"World.xlsx")); foreach(var name in new[]{"Npc","Spawn","Block"}) Check("World.xlsx/"+name,()=>{var sheet=book.Worksheet(name); int cols=sheet.Row(1).LastCellUsed()?.Address.ColumnNumber??0; var keys=Enumerable.Range(1,cols).Select(c=>sheet.Cell(1,c).GetString().Split(':')[0].Trim()).ToArray(); if(keys.Any(string.IsNullOrWhiteSpace)||keys.Distinct().Count()!=cols||!keys.Contains("ZoneId")) Add("World.xlsx/"+name,"잘못된 헤더"); var fields=Rows(name).SelectMany(n=>n!.AsObject().Select(p=>p.Key)).Distinct(); foreach(var field in fields.Where(f=>!keys.Contains(f))) Add("World.xlsx/"+name,"JSON 필드에 대응하는 헤더 없음: "+field); });});
        Add("Summary",$"맵 {files.Length}개 검사. 런타임, 이동 가능성, Excel 셀 값 동기화는 미검증.","INFO"); return issues.OrderBy(r=>r.Level=="ERROR"?0:r.Level=="WARN"?1:2).ThenBy(r=>r.File,StringComparer.Ordinal).ToList();
    }
}
