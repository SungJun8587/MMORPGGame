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
    readonly Button compare = new() { Text="이전 JSON 보고서 비교", AutoSize=true, Enabled=false };
    readonly Button history = new() { Text="검사 이력", AutoSize=true };
    readonly Button locate = new() { Text="선택 파일 위치", AutoSize=true };
    readonly Button openMap = new() { Text="관련 맵 열기", AutoSize=true };
    readonly Label status = new() { AutoSize=true, Text="준비" };
    internal sealed record Issue(string Level,string File,string Message);
    List<Issue> result = new();
    readonly ComboBox filter = new() { DropDownStyle=ComboBoxStyle.DropDownList, Width=100 };
    void RefreshRows() { grid.Rows.Clear(); foreach(var r in result.Where(r=>filter.SelectedIndex<=0 || r.Level==filter.SelectedItem?.ToString())) grid.Rows.Add(r.Level,r.File,r.Message); }
    public WorldAuditDialog(string root)
    {
        if(string.IsNullOrWhiteSpace(root)||!Directory.Exists(Path.Combine(root,"Maps")))throw new IOException("Select valid GameData first.");
        this.root=Path.GetFullPath(root); Text="World Audit | 통합 데이터 검증"; Width=1100; Height=700;
        var bar=new FlowLayoutPanel { Dock=DockStyle.Top, Height=48 }; filter.Items.AddRange(new object[]{"전체","ERROR","WARN","INFO"}); filter.SelectedIndex=0; bar.Controls.AddRange(new Control[]{scan,save,compare,history,locate,openMap,filter,status}); filter.SelectedIndexChanged+=(_,_)=>RefreshRows();
        grid.Columns.Add("level","수준"); grid.Columns.Add("file","파일"); grid.Columns.Add("message","검사 결과"); grid.Columns[2].FillWeight=250;
        Controls.Add(grid); Controls.Add(bar); StudioTheme.Apply(this);
        scan.Click += async (_,_) => { scan.Enabled=false; save.Enabled=false; status.Text="검사 중..."; try { var rows=await Task.Run(()=>Audit(this.root)); if(IsDisposed)return; result=rows; RefreshRows(); string historyNote = SaveAuditHistory(rows); status.Text=$"오류 {rows.Count(r=>r.Level=="ERROR")} / 경고 {rows.Count(r=>r.Level=="WARN")}" + historyNote; save.Enabled=true; compare.Enabled=true; } catch(Exception ex) { if(!IsDisposed)status.Text=ex.Message; } finally { if(!IsDisposed)scan.Enabled=true; } };
        history.Click += (_,_) => {
            try {
                var folder = GetHistoryDirectory();
                var files = Directory.Exists(folder) ? Directory.GetFiles(folder, "WorldAudit-*.json").OrderByDescending(Path.GetFileName).ToArray() : Array.Empty<string>();
                if (files.Length == 0) { MessageBox.Show(this, "저장된 검사 이력이 없습니다."); return; }
                using var viewer = new Form { Text="월드 검사 이력", Width=920, Height=600, StartPosition=FormStartPosition.CenterParent };
                var list = new ListBox { Dock=DockStyle.Left, Width=320 };
                var details = new TextBox { Dock=DockStyle.Fill, Multiline=true, ReadOnly=true, ScrollBars=ScrollBars.Both, WordWrap=false };
                foreach (var file in files) list.Items.Add(Path.GetFileName(file));
                list.SelectedIndexChanged += (_,_) => {
                    if (list.SelectedIndex < 0) return;
                    try {
                        using var doc = JsonDocument.Parse(File.ReadAllText(files[list.SelectedIndex]));
                        var previous = ReadIssueKeys(doc.RootElement);
                        var current = result.Select(IssueKey).ToHashSet(StringComparer.Ordinal);
                        details.Text = $"파일: {files[list.SelectedIndex]}{Environment.NewLine}기록된 오류/경고: {previous.Count}{Environment.NewLine}현재 결과와 비교 (현재 검사를 먼저 실행하세요){Environment.NewLine}신규: {current.Except(previous).Count()} / 해결: {previous.Except(current).Count()} / 유지: {current.Intersect(previous).Count()}";
                    } catch(Exception ex) { details.Text="이력 읽기 실패: " + ex.Message; }
                };
                viewer.Controls.Add(details); viewer.Controls.Add(list); list.SelectedIndex=0; viewer.ShowDialog(this);
            } catch(Exception ex) { MessageBox.Show(this, "검사 이력 열기 실패: " + ex.Message); }
        };
        locate.Click += (_,_) => {
            if (grid.CurrentRow == null) return;
            var relative = Convert.ToString(grid.CurrentRow.Cells[1].Value) ?? "";
            var candidate = relative.Split('/')[0];
            string path;
            try {
                path = Path.GetFullPath(Path.Combine(this.root, candidate));
                var prefix = this.root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return;
                if (!File.Exists(path) && !Directory.Exists(path)) {
                    MessageBox.Show(this, "해당 항목의 실제 파일을 찾지 못했습니다: " + relative); return;
                }
                if (File.Exists(path)) System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", "/select,\"" + path + "\"") { UseShellExecute = true });
                else System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
            } catch(Exception ex) { MessageBox.Show(this, ex.Message); }
        };
        openMap.Click += (_,_) => {
            if (grid.CurrentRow == null) return;
            string file = Convert.ToString(grid.CurrentRow.Cells[1].Value) ?? "";
            string message = Convert.ToString(grid.CurrentRow.Cells[2].Value) ?? "";
            try {
                string? mapPath = ResolveIssueMap(file, message);
                if (mapPath == null) {
                    MessageBox.Show(this, "관련 맵을 특정할 수 없습니다. 오류 메시지의 ZoneId 또는 맵 파일을 확인하세요.", "맵 열기");
                    return;
                }
                var psi = new System.Diagnostics.ProcessStartInfo {
                    FileName = System.Windows.Forms.Application.ExecutablePath,
                    UseShellExecute = false,
                    WorkingDirectory = Path.GetDirectoryName(System.Windows.Forms.Application.ExecutablePath) ?? this.root
                };
                psi.ArgumentList.Add(mapPath);
                psi.ArgumentList.Add(this.root);
                if (TryParseIssueCoordinates(message, out float x, out float y)) {
                    psi.ArgumentList.Add("--focus");
                    psi.ArgumentList.Add(x.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    psi.ArgumentList.Add(y.ToString(System.Globalization.CultureInfo.InvariantCulture));
                }
                System.Diagnostics.Process.Start(psi);
            } catch (Exception ex) { MessageBox.Show(this, "맵 열기 실패: " + ex.Message); }
        };
        compare.Click += (_,_) => {
            using var picker = new OpenFileDialog { Filter = "WorldAudit JSON|*.json", Title = "이전 검사 보고서 선택" };
            if (picker.ShowDialog(this) != DialogResult.OK) return;
            try {
                using var doc = JsonDocument.Parse(File.ReadAllText(picker.FileName));
                var previous = ReadIssueKeys(doc.RootElement);
                var current = result.Select(r => r.Level + "\u001f" + r.File + "\u001f" + r.Message).ToHashSet(StringComparer.Ordinal);
                var added = current.Except(previous).ToList();
                var resolved = previous.Except(current).ToList();
                string Format(string value) => value.Replace('\u001f', ' ');
                var lines = new List<string> { $"신규 {added.Count}건 / 해결 {resolved.Count}건 / 유지 {current.Intersect(previous).Count()}건", "", "[신규]" };
                lines.AddRange(added.Select(Format)); lines.Add(""); lines.Add("[해결]"); lines.AddRange(resolved.Select(Format));
                using var viewer = new Form { Text = "월드 감사 결과 비교", Width = 950, Height = 650, StartPosition = FormStartPosition.CenterParent };
                viewer.Controls.Add(new TextBox { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false, Dock = DockStyle.Fill, Text = string.Join(Environment.NewLine, lines) });
                viewer.ShowDialog(this);
            } catch(Exception ex) { MessageBox.Show(this, "보고서 비교 실패: " + ex.Message); }
        };
        save.Click += (_,_) => { using var d=new SaveFileDialog { Filter="Text report|*.txt|JSON report|*.json", FileName="WorldAudit.txt" }; if(d.ShowDialog(this)==DialogResult.OK)try { if(d.FilterIndex==2) File.WriteAllText(d.FileName,JsonSerializer.Serialize(new { Root=root, CheckedUtc=DateTime.UtcNow, Passed=!result.Any(r=>r.Level=="ERROR"), Issues=result },new JsonSerializerOptions{WriteIndented=true})); else File.WriteAllLines(d.FileName,result.Select(r=>$"{r.Level}\t{r.File}\t{r.Message}"),new System.Text.UTF8Encoding(true)); } catch(Exception ex){MessageBox.Show(this,ex.Message);} };
    }
    private static string IssueKey(Issue issue) => issue.Level + "\u001f" + issue.File + "\u001f" + issue.Message;

    private static HashSet<string> ReadIssueKeys(JsonElement rootElement) => WorldAuditHistoryReader.ReadKeys(rootElement);

    private string GetHistoryDirectory() => GameToolHistoryPaths.ForProject("WorldAuditHistory", root);

    private string SaveAuditHistory(List<Issue> issues)
    {
        try {
            string folder = GetHistoryDirectory();
            Directory.CreateDirectory(folder);
            string stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fffffff", System.Globalization.CultureInfo.InvariantCulture);
            string file = Path.Combine(folder, "WorldAudit-" + stamp + ".json");
            string temp = file + ".tmp";
            try {
                File.WriteAllText(temp, JsonSerializer.Serialize(new {
                    Root=root, CheckedUtc=DateTime.UtcNow, Passed=!issues.Any(r=>r.Level=="ERROR"), Issues=issues
                }, new JsonSerializerOptions { WriteIndented=true }), new System.Text.UTF8Encoding(false));
                File.Move(temp, file);
            } finally { if (File.Exists(temp)) File.Delete(temp); }
            // Retain the latest 100 scans per project.
            foreach (string old in Directory.GetFiles(folder, "WorldAudit-*.json")
                .OrderByDescending(Path.GetFileName).Skip(100)) {
                try { File.Delete(old); } catch (IOException) { /* Keep scan successful. */ }
                catch (UnauthorizedAccessException) { /* Keep scan successful. */ }
            }
            return " / 이력 저장됨";
        } catch (Exception ex) { return " / 이력 저장 실패: " + ex.Message; }
    }

    // Only explicit X/Y pairs are interpreted as world coordinates; unrelated numbers are ignored.
    private static bool TryParseIssueCoordinates(string message, out float x, out float y)
    {
        x = y = 0;
        var match = System.Text.RegularExpressions.Regex.Match(message,
            @"\bX\s*=\s*(-?\d+(?:\.\d+)?)\s*[,;\s]+Y\s*=\s*(-?\d+(?:\.\d+)?)\b",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        return match.Success &&
            float.TryParse(match.Groups[1].Value, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out x) &&
            float.TryParse(match.Groups[2].Value, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out y) &&
            float.IsFinite(x) && float.IsFinite(y);
    }

    // Open the matching map without changing any map data. Coordinates are not yet passed to the editor.
    private string? ResolveIssueMap(string issueFile, string message)
    {
        string mapsRoot = Path.GetFullPath(Path.Combine(root, "Maps"));
        string prefix = mapsRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!Directory.Exists(mapsRoot)) return null;
        if (issueFile.EndsWith(".map.json", StringComparison.OrdinalIgnoreCase) ||
            issueFile.EndsWith(".layout.json", StringComparison.OrdinalIgnoreCase)) {
            string path = Path.IsPathRooted(issueFile) ? Path.GetFullPath(issueFile) : Path.GetFullPath(Path.Combine(root, issueFile));
            if (path.EndsWith(".layout.json", StringComparison.OrdinalIgnoreCase))
                path = path.Substring(0, path.Length - ".layout.json".Length) + ".map.json";
            return path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && File.Exists(path) ? path : null;
        }
        var match = System.Text.RegularExpressions.Regex.Match(message, @"\bZoneId\s*=\s*(\d+)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (!match.Success || !uint.TryParse(match.Groups[1].Value, out uint zone) || zone == 0) return null;
        foreach (string path in Directory.EnumerateFiles(mapsRoot, "*.map.json", SearchOption.TopDirectoryOnly)) {
            try {
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                if (doc.RootElement.TryGetProperty("ZoneId", out var id) && id.TryGetUInt32(out uint current) && current == zone)
                    return path;
            } catch (JsonException) { /* Corrupt maps are reported by Audit. */ }
            catch (IOException) { /* A file may disappear while scanning. */ }
        }
        return null;
    }

    internal static List<Issue> Audit(string root, System.Threading.CancellationToken token = default)
    {
        var issues=new List<Issue>(); var zones=new Dictionary<int,(double W,double H)>();
        void Add(string file,string message,string level="ERROR")=>issues.Add(new(level,file,message));
        JsonObject Read(string path)=>JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        double N(JsonNode? n,string key)=>n?[key] is JsonValue v && v.TryGetValue<double>(out var x)?x:double.NaN;
        string S(JsonNode? n,string key)=>n?[key]?.ToString()??"";
        bool Id(double n)=>double.IsFinite(n)&&n>0&&n<=int.MaxValue&&n==Math.Truncate(n);
        bool Inside(JsonNode? n,(double W,double H) b)=>N(n,"X")>=0&&N(n,"Y")>=0&&N(n,"X")<b.W&&N(n,"Y")<b.H;
        void Check(string file,Action action){token.ThrowIfCancellationRequested();try{action();}catch(OperationCanceledException){throw;}catch(Exception ex){Add(file,ex.Message);}}
        JsonArray Rows(string name)=>Read(Path.Combine(root,name+".json"))[name]!.AsArray();
        var sprites=new HashSet<string>(StringComparer.Ordinal); bool atlasReady=false;
        string assets=MapAssetPaths.Resolve(root);
        Check("Atlas.json",()=>{var a=AtlasFile.Load(Path.Combine(assets,"Atlas.json"),out var error); if(a==null)throw new InvalidDataException(error); var sizes=new List<(int,int)>(); foreach(var p in new[]{a.Image}.Concat(a.AdditionalImages)){using var img=Image.FromFile(Path.Combine(assets,p));sizes.Add((img.Width,img.Height));} var bad=a.ValidatePages(sizes); if(bad!=null)Add("Atlas.json",bad); foreach(var p in Read(Path.Combine(assets,"Atlas.json"))["Sprites"]!.AsObject())sprites.Add(p.Key); atlasReady=true;});
        var files=Directory.GetFiles(Path.Combine(root,"Maps"),"*.map.json").Where(p=>!p.EndsWith(".tmp.map.json",StringComparison.OrdinalIgnoreCase)).ToArray(); if(files.Length==0)Add("Maps","맵 파일 없음");
        foreach(var path in files) Check(path,()=>{var m=Read(path); double z=N(m,"ZoneId"),w=N(m,"WorldWidth"),h=N(m,"WorldHeight"); if(!Id(z)||!double.IsFinite(w)||!double.IsFinite(h)||w<=0||h<=0){Add(path,"잘못된 존 ID 또는 월드 크기");return;} if(!zones.TryAdd((int)z,(w,h)))Add(path,"중복 ZoneId"); var loaded=MapIo.Load(path,out string mapError); if(loaded==null) Add(path,"MapIo: "+mapError); else { long cells=(long)loaded.Width*loaded.Height; if(cells<=0 || loaded.TileSize<=0 || loaded.Tiles.LongLength!=cells || loaded.Blocked.LongLength!=cells) Add(path,"타일/충돌 배열 규격 불일치"); var tileIds=loaded.TileDefs.Select(t=>(int)t.Id).ToHashSet(); if(tileIds.Count!=loaded.TileDefs.Count) Add(path,"중복 TileDef ID"); if(loaded.Tiles.Any(t=>!tileIds.Contains(t))) Add(path,"정의되지 않은 타일 ID"); }
        var layoutPath=path.Substring(0,path.Length-".map.json".Length)+".layout.json"; Check(layoutPath,()=>{var l=Read(layoutPath); if(N(l,"ZoneId")!=z || N(l,"WorldWidth")!=w || N(l,"WorldHeight")!=h) Add(layoutPath,"맵과 서버 레이아웃 불일치"); double x=N(l,"SpawnX"),y=N(l,"SpawnY"); if(!(x>=0&&y>=0&&x<w&&y<h)) Add(layoutPath,"시작 위치 범위 오류");}); var templates=m["Templates"]!.AsObject(); foreach(var t in m["TileDefs"]!.AsArray()){var s=S(t,"Sprite");if(atlasReady&&s.Length>0&&!sprites.Contains(s))Add(path,"누락 타일 Sprite: "+s);} foreach(var o in m["Objects"]!.AsArray()){token.ThrowIfCancellationRequested();var key=S(o,"Template");if(!templates.TryGetPropertyValue(key,out var t)||t==null)Add(path,"누락 Template: "+key);else if(atlasReady&&!sprites.Contains(S(t,"Sprite")))Add(path,"누락 Object Sprite: "+key);if(!Inside(o,(w,h)))Add(path,"월드 밖 Object: "+key,"WARN");} });
        var monsters=new HashSet<double>(); bool monsterReady=false;
        foreach(var name in new[]{"Monster","Npc","Spawn","Block"}) Check(name+".json",()=>{var ids=new HashSet<double>();foreach(var n in Rows(name)){token.ThrowIfCancellationRequested();if(name=="Monster"||name=="Npc"){var id=N(n,"Id");if(!Id(id)||!ids.Add(id))Add(name,"잘못되거나 중복된 ID: "+id);if(name=="Monster"){if(Id(id))monsters.Add(id); if(!Id(N(n,"Level"))) Add(name,"잘못된 몬스터 레벨: "+id);continue;}} var z=N(n,"ZoneId");if(!Id(z)||!zones.TryGetValue((int)z,out var b)){Add(name,"검증 가능한 맵 없음: ZoneId="+z,"WARN");}else if(name!="Block"&&!Inside(n,b))Add(name,"월드 밖 좌표: ZoneId="+z+" X="+N(n,"X")+" Y="+N(n,"Y"));if(name=="Spawn"&&((monsterReady&&!monsters.Contains(N(n,"MonsterId")))||!Id(N(n,"Count"))||!double.IsFinite(N(n,"Radius"))||N(n,"Radius")<0))Add(name,"잘못된 스폰: "+S(n,"MonsterId"));if(name=="Block"&&(!double.IsFinite(N(n,"X"))||!double.IsFinite(N(n,"Y")))) Add(name,"잘못된 충돌 좌표");if(name=="Block"&&!(S(n,"Type")=="Circle"?N(n,"R")>0:S(n,"Type")=="Rect"&&N(n,"W")>0&&N(n,"H")>0))Add(name,"잘못된 충돌 형상");} if(name=="Monster")monsterReady=true;});
        foreach(var zone in zones.Keys.OrderBy(z=>z)) Check($"Zone{zone}/Ground",()=>ChunkIntegrityAudit.Scan(Path.Combine(assets,$"Zone{zone}","Ground"), (file,message,level)=>Add(file,message,level)));
        Check("QuestObjective.json",()=>{var quests=Rows("Quest").Select(n=>N(n,"Id")).ToHashSet(); var npcs=Rows("Npc").Select(n=>N(n,"Id")).ToHashSet(); var spawned=Rows("Spawn").Select(n=>N(n,"MonsterId")).ToHashSet(); foreach(var n in Rows("QuestObjective")){token.ThrowIfCancellationRequested();var id=N(n,"QuestId"); var target=N(n,"TargetId"); if(!quests.Contains(id)) Add("QuestObjective.json","누락 Quest: "+id); if(S(n,"Kind")=="TalkNpc"&&!npcs.Contains(target)) Add("QuestObjective.json","누락 NPC: "+target); if(S(n,"Kind")=="Kill"&&target>0&&(!monsters.Contains(target)||!spawned.Contains(target))) Add("QuestObjective.json","몬스터 정의 또는 스폰 누락: "+target); }});
        Check("World.xlsx",()=>{using var book=new XLWorkbook(Path.Combine(root,"World.xlsx")); foreach(var name in new[]{"Npc","Spawn","Block"}) Check("World.xlsx/"+name,()=>{var sheet=book.Worksheet(name); int cols=sheet.Row(1).LastCellUsed()?.Address.ColumnNumber??0; var keys=Enumerable.Range(1,cols).Select(c=>sheet.Cell(1,c).GetString().Split(':')[0].Trim()).ToArray(); if(keys.Any(string.IsNullOrWhiteSpace)||keys.Distinct().Count()!=cols||!keys.Contains("ZoneId")) Add("World.xlsx/"+name,"잘못된 헤더"); var fields=Rows(name).SelectMany(n=>n!.AsObject().Select(p=>p.Key)).Distinct(); foreach(var field in fields.Where(f=>!keys.Contains(f))) Add("World.xlsx/"+name,"JSON 필드에 대응하는 헤더 없음: "+field); });});
        Add("Summary",$"맵 {files.Length}개 검사. 런타임, 이동 가능성, Excel 셀 값 동기화는 미검증.","INFO"); return issues.OrderBy(r=>r.Level=="ERROR"?0:r.Level=="WARN"?1:2).ThenBy(r=>r.File,StringComparer.Ordinal).ToList();
    }
}
