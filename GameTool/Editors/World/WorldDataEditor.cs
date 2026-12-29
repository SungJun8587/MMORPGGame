using System;
using Game.MapCore;
using System.IO;
using System.Drawing;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Forms;
namespace Game.Tool;
internal sealed class WorldDataEditor : Form
{
    readonly JsonObject npc, spawn, layout, blocks;
    readonly MapFile world;
    readonly int zoneId;
    readonly string mapName, layoutName;
    readonly string sourceRoot;
    readonly NumericUpDown scale = new() { Minimum=0.1m, Maximum=10, DecimalPlaces=2, Increment=0.1m, Width=70 };
    readonly NumericUpDown rotation = new() { Minimum=-360, Maximum=360, DecimalPlaces=1, Width=70 };
    readonly CheckBox paintBlock = new() { Text="차단", Checked=true, AutoSize=true };
    readonly ListBox list = new() { Dock=DockStyle.Fill };
    readonly Panel canvas = new() { Dock=DockStyle.Fill, BackColor=Color.FromArgb(32,42,35) };
    readonly ComboBox mode = new() { DropDownStyle=ComboBoxStyle.DropDownList, Width=120 };
    readonly Label status = new() { Dock=DockStyle.Bottom, Height=36 };
    readonly NumericUpDown x = Number(), y = Number();
    readonly TextBox search = new() { Width=130 };
    readonly NumericUpDown minLevel = new() { Minimum=0, Maximum=100000, Width=65 };
    readonly NumericUpDown maxLevel = new() { Minimum=0, Maximum=100000, Width=65 };
    readonly CheckBox showAll = new() { Text="필터 외 스폰 표시", AutoSize=true };
    JsonNode[] visibleRows = Array.Empty<JsonNode>();
    readonly NumericUpDown count = new() { Minimum=1, Maximum=int.MaxValue, Width=75 };
    readonly NumericUpDown radius = new() { Minimum=0, Maximum=100000, DecimalPlaces=2, Width=80 };
    readonly JsonArray monsters;
    bool updating, dragging;
    string? lastOutputFolder;
    static NumericUpDown Number()=>new() { Minimum=0, Maximum=499.99m, DecimalPlaces=2, Width=90 };
    static JsonObject LoadJson(string p)=>JsonNode.Parse(File.ReadAllText(p))!.AsObject();
    static double N(JsonNode n,string k)=>n[k]?.GetValue<double>()??0;
    static JsonArray Rows(JsonObject n,string k)=>n[k]!.AsArray();
    public WorldDataEditor(string root, string mapPath)
    {
        sourceRoot=Path.GetFullPath(root);
        mapName=Path.GetFileName(mapPath);
        layoutName=mapName.Replace(".map.json",".layout.json",StringComparison.OrdinalIgnoreCase);
        world=MapIo.Load(mapPath,out string error) ?? throw new InvalidDataException(error);
        if (world.ZoneId > int.MaxValue) throw new InvalidDataException("Zone ID exceeds Int32 range");
        zoneId=checked((int)world.ZoneId);
        if(zoneId<=0 || world.WorldWidth<=0 || world.WorldHeight<=0) throw new InvalidDataException("Invalid world dimensions or zone ID");
        x.Maximum=Math.Max(0,(decimal)world.WorldWidth-0.01m); y.Maximum=Math.Max(0,(decimal)world.WorldHeight-0.01m);
        monsters=Rows(LoadJson(Path.Combine(root,"Monster.json")),"Monster");
        npc=LoadJson(Path.Combine(root,"Npc.json")); spawn=LoadJson(Path.Combine(root,"Spawn.json")); blocks=LoadJson(Path.Combine(root,"Block.json")); layout=LoadJson(Path.Combine(root,"Maps",layoutName));
        if(N(layout,"ZoneId")!=zoneId || N(layout,"WorldWidth")!=world.WorldWidth || N(layout,"WorldHeight")!=world.WorldHeight) throw new InvalidDataException("Map/layout mismatch");
        Text=$"GameTool | Zone{zoneId} 월드 데이터 | {world.WorldWidth} × {world.WorldHeight}"; Width=1100; Height=800; MinimumSize=new Size(720,500);
        var bar=new FlowLayoutPanel { Dock=DockStyle.Top, Height=145 };
        mode.Items.AddRange(new object[]{"NPC","몬스터 / 보스","시작 위치","오브젝트","충돌 타일"}); mode.SelectedIndex=0;
        bar.Controls.Add(mode); bar.Controls.Add(new Label{Text="X",AutoSize=true}); bar.Controls.Add(x); bar.Controls.Add(new Label{Text="Y",AutoSize=true}); bar.Controls.Add(y);
        var save=new Button{Text="검증 및 별도 폴더 저장",AutoSize=true}; bar.Controls.Add(save); bar.Controls.Add(OutputFolderButton.Create(() => lastOutputFolder)); bar.Controls.Add(new Label{Text="Scale",AutoSize=true}); bar.Controls.Add(scale); bar.Controls.Add(new Label{Text="Rotation",AutoSize=true}); bar.Controls.Add(rotation); bar.Controls.Add(paintBlock);
        bar.Controls.AddRange(new Control[]{new Label{Text="검색",AutoSize=true},search,new Label{Text="최소 Lv",AutoSize=true},minLevel,new Label{Text="최대 Lv (0=전체)",AutoSize=true},maxLevel,new Label{Text="개수",AutoSize=true},count,new Label{Text="반경",AutoSize=true},radius});
        var audit=new Button{Text="스폰 배치 검사",AutoSize=true}; bar.Controls.Add(audit); bar.Controls.Add(showAll);
        audit.Click+=(_,_)=>ReviewSpawns(); showAll.CheckedChanged+=(_,_)=>canvas.Invalidate();
        maxLevel.ValueChanged+=(_,_)=>RefreshList();
        search.TextChanged+=(_,_)=>RefreshList(); minLevel.ValueChanged+=(_,_)=>RefreshList();
        count.ValueChanged+=(_,_)=>ApplySpawn(); radius.ValueChanged+=(_,_)=>ApplySpawn();
        scale.ValueChanged+=(_,_)=>ApplyObject(); rotation.ValueChanged+=(_,_)=>ApplyObject();
        var split=new SplitContainer{Dock=DockStyle.Fill,SplitterDistance=250}; split.Panel1.Controls.Add(list); split.Panel2.Controls.Add(canvas); Controls.Add(split); Controls.Add(status); Controls.Add(bar);
        mode.SelectedIndexChanged+=(_,_)=>RefreshList(); list.SelectedIndexChanged+=(_,_)=>SelectRow(); x.ValueChanged+=(_,_)=>Apply(); y.ValueChanged+=(_,_)=>Apply();
        canvas.Paint+=(_,e)=>Draw(e.Graphics); canvas.Resize+=(_,_)=>canvas.Invalidate();
        canvas.MouseDown+=(_,e)=>{if(e.Button==MouseButtons.Left && Area().Contains(e.Location)){ if(mode.SelectedIndex==4){PaintCell(e.Location);return;} if(!Pick(e.Location))return; dragging=true; canvas.Capture=true; }};
        canvas.MouseDoubleClick+=(_,e)=>{if(e.Button==MouseButtons.Left&&mode.SelectedIndex<4&&Area().Contains(e.Location))MoveSelection(e.Location);};
        canvas.MouseMove+=(_,e)=>{if(dragging) MoveSelection(e.Location);}; canvas.MouseUp+=(_,_)=>{dragging=false;canvas.Capture=false;}; canvas.MouseCaptureChanged+=(_,_)=>dragging=false;
        save.Click+=(_,_)=>Export(); RefreshList();
    }
    JsonNode? Monster(JsonNode n)=>monsters.FirstOrDefault(m=>m!=null&&N(m,"Id")==N(n,"MonsterId"));
    string RowText(JsonNode n)=>mode.SelectedIndex==0?$"{n["Id"]} {n["Name"]}":mode.SelectedIndex==1?$"{n["MonsterId"]} {Monster(n)?["Name"]} Lv.{Monster(n)?["Level"]} × {n["Count"]}":"캐릭터 시작 위치";
    bool Matches(JsonNode n)
    {
        if(mode.SelectedIndex>=2)return true;
        if(mode.SelectedIndex==0)return RowText(n).Contains(search.Text,StringComparison.OrdinalIgnoreCase);
        var m=Monster(n);
        string key=$"{n["MonsterId"]} {m?["Name"]} Lv.{m?["Level"]}";
        if(!key.Contains(search.Text,StringComparison.OrdinalIgnoreCase))return false;
        return (minLevel.Value==0 && maxLevel.Value==0) || (m!=null && N(m,"Level") >= (double)minLevel.Value && (maxLevel.Value==0 || N(m,"Level") <= (double)maxLevel.Value));
    }
    JsonNode[] ZoneSpawns()=>Rows(spawn,"Spawn").Where(n=>n!=null&&N(n,"ZoneId")==zoneId).Select(n=>n!).ToArray();
    void ReviewSpawns()
    {
        var rows=ZoneSpawns(); var issues=new System.Collections.Generic.List<string>();
        double total=0;
        for(int i=0;i<rows.Length;i++)
        {
            var n=rows[i]; double px=N(n,"X"),py=N(n,"Y"),r=N(n,"Radius"),c=N(n,"Count");
            string tag=$"#{i+1} Monster {n["MonsterId"]} ({px:0.##}, {py:0.##})";
            if(Monster(n)==null)issues.Add(tag+": 몬스터 정의 없음");
            if(!double.IsFinite(c)||c<1||c>int.MaxValue||c!=Math.Truncate(c))issues.Add(tag+": 개수 오류"); else total+=c;
            if(!double.IsFinite(px)||!double.IsFinite(py)||px<0||py<0||px>=world.WorldWidth||py>=world.WorldHeight)issues.Add(tag+": 중심 좌표 범위 오류");
            else if(Blocked(px,py))issues.Add(tag+": 중심 이동 차단");
            if(!double.IsFinite(r)||r<0)issues.Add(tag+": 반경 오류");
            else if(px-r<0||py-r<0||px+r>world.WorldWidth||py+r>world.WorldHeight)issues.Add(tag+": 스폰 반경이 월드 경계를 넘음 (검토)");
        }
        foreach(var group in rows.GroupBy(n=>(N(n,"MonsterId"),N(n,"X"),N(n,"Y"))).Where(g=>g.Count()>1))
            issues.Add($"동일 몬스터/중심 중복: {group.Key.Item1} ({group.Key.Item2}, {group.Key.Item3}) × {group.Count()}");
        using var dialog=new Form{Text=$"Zone{zoneId} 스폰 검사",Width=800,Height=520,StartPosition=FormStartPosition.CenterParent};
        var report=new TextBox{Multiline=true,ReadOnly=true,ScrollBars=ScrollBars.Both,WordWrap=false,Dock=DockStyle.Fill,Text=$"스폰 행: {rows.Length} / 설정 개수 합계: {total:0} / 검토 항목: {issues.Count}\r\n"+string.Join("\r\n",issues)};
        dialog.Controls.Add(report);dialog.ShowDialog(this);
    }
    void ApplySpawn(){if(updating||mode.SelectedIndex!=1||Selected() is not JsonNode n)return; n["Count"]=(int)count.Value;n["Radius"]=(double)radius.Value;updating=true;try{int index=Array.IndexOf(visibleRows,n);if(index>=0){list.Items[index]=RowText(n);list.SelectedIndex=index;}}finally{updating=false;}status.Text="스폰 편집 중 — 별도 저장 필요";canvas.Invalidate();}
    JsonNode[] FilterRows()=>mode.SelectedIndex>=3?Array.Empty<JsonNode>():mode.SelectedIndex==2?new JsonNode[]{layout}:Rows(mode.SelectedIndex==0?npc:spawn,mode.SelectedIndex==0?"Npc":"Spawn").Where(n=>n!=null && N(n,"ZoneId")==zoneId).Select(n=>n!).Where(Matches).ToArray();
    JsonNode[] Current()=>visibleRows;
    JsonNode? Selected()=>list.SelectedIndex>=0 && list.SelectedIndex<Current().Length?Current()[list.SelectedIndex]:null;
    string XKey=>mode.SelectedIndex==2?"SpawnX":"X"; string YKey=>mode.SelectedIndex==2?"SpawnY":"Y";
    void RefreshList()
    {
        var previous=Selected();
        updating=true; list.BeginUpdate();
        try
        {
            visibleRows=FilterRows(); list.Items.Clear();
            search.Enabled=mode.SelectedIndex<2; minLevel.Enabled=maxLevel.Enabled=count.Enabled=radius.Enabled=showAll.Enabled=mode.SelectedIndex==1;
            scale.Enabled=rotation.Enabled=mode.SelectedIndex==3; paintBlock.Enabled=mode.SelectedIndex==4;
            if(mode.SelectedIndex==3)foreach(var o in world.Objects)list.Items.Add(o.Template);
            foreach(var n in visibleRows)list.Items.Add(RowText(n));
            int index=Array.IndexOf(visibleRows,previous);
            if(list.Items.Count>0)list.SelectedIndex=index>=0?index:0;
        }
        finally{list.EndUpdate();updating=false;}
        SelectRow();
        if(mode.SelectedIndex==1)status.Text=$"스폰 표시 {visibleRows.Length}/{ZoneSpawns().Length} — 최대 Lv 0은 제한 없음";
        canvas.Invalidate();
    }
    MapObject? SelectedObject()=>mode.SelectedIndex==3 && list.SelectedIndex>=0 && list.SelectedIndex<world.Objects.Count?world.Objects[list.SelectedIndex]:null;
    void SelectRow(){if(updating)return;if(SelectedObject() is MapObject o){updating=true;try{x.Value=Math.Clamp((decimal)o.X,0,x.Maximum);y.Value=Math.Clamp((decimal)o.Y,0,y.Maximum);scale.Value=Math.Clamp((decimal)o.Scale,scale.Minimum,scale.Maximum);rotation.Value=Math.Clamp((decimal)o.Rotation,rotation.Minimum,rotation.Maximum);}finally{updating=false;}canvas.Invalidate();return;}var n=Selected(); if(n==null)return; updating=true; try{x.Value=Math.Clamp((decimal)N(n,XKey),x.Minimum,x.Maximum);y.Value=Math.Clamp((decimal)N(n,YKey),y.Minimum,y.Maximum);if(mode.SelectedIndex==1){count.Value=Math.Clamp((decimal)N(n,"Count"),count.Minimum,count.Maximum);radius.Value=Math.Clamp((decimal)N(n,"Radius"),radius.Minimum,radius.Maximum);}}finally{updating=false;} canvas.Invalidate();}
    void ApplyObject(){if(updating || SelectedObject() is not MapObject o)return; o.X=(float)x.Value;o.Y=(float)y.Value;o.Scale=(float)scale.Value;o.Rotation=(float)rotation.Value;RebuildBlocks();canvas.Invalidate();}
    void Apply(){if(mode.SelectedIndex==3){ApplyObject();return;}if(updating || Selected() is not JsonNode n)return; n[XKey]=(double)x.Value;n[YKey]=(double)y.Value;status.Text="편집 중 — 원본은 변경되지 않았습니다.";canvas.Invalidate();}
    RectangleF Area(){float s=Math.Max(0.00001f,Math.Min((canvas.Width-24f)/world.WorldWidth,(canvas.Height-24f)/world.WorldHeight));float w=s*world.WorldWidth,h=s*world.WorldHeight;return new RectangleF((canvas.Width-w)/2,(canvas.Height-h)/2,w,h);}
    bool Pick(Point p){var a=Area();int best=-1;double distance=144;var rows=Current();for(int i=0;i<(mode.SelectedIndex==3?world.Objects.Count:rows.Length);i++){double px=mode.SelectedIndex==3?world.Objects[i].X:N(rows[i],XKey),py=mode.SelectedIndex==3?world.Objects[i].Y:N(rows[i],YKey);double d=Math.Pow(p.X-a.X-px*a.Width/world.WorldWidth,2)+Math.Pow(p.Y-a.Y-py*a.Height/world.WorldHeight,2);if(d<=distance){best=i;distance=d;}}if(best<0)return false;list.SelectedIndex=best;return true;}
    void MoveSelection(Point p){if(Selected()==null && SelectedObject()==null)return;var a=Area(); updating=true;try{x.Value=Math.Clamp((decimal)((p.X-a.X)*world.WorldWidth/a.Width),0,x.Maximum);y.Value=Math.Clamp((decimal)((p.Y-a.Y)*world.WorldHeight/a.Height),0,y.Maximum);}finally{updating=false;}Apply();}
    void PaintCell(Point p){var a=Area();int ix=(int)((p.X-a.X)*world.Width/a.Width),iy=(int)((p.Y-a.Y)*world.Height/a.Height);if(ix<0||iy<0||ix>=world.Width||iy>=world.Height)return;world.Blocked[iy*world.Width+ix]=(byte)(paintBlock.Checked?1:0);RebuildBlocks();status.Text="추가 차단 수정 (지형 자체 차단은 유지)";canvas.Invalidate();}
    void RebuildBlocks(){var rows=Rows(blocks,"Block");for(int i=rows.Count-1;i>=0;i--)if(rows[i] is JsonNode n && N(n,"ZoneId")==zoneId)rows.RemoveAt(i);foreach(var b in BlockExport.BuildBlocks(world))rows.Add(new JsonObject{["ZoneId"]=zoneId,["Type"]=b.Type,["X"]=b.X,["Y"]=b.Y,["W"]=b.W,["H"]=b.H,["R"]=b.R});}
    void Draw(Graphics g){var a=Area();float s=a.Width/world.WorldWidth;g.FillRectangle(Brushes.DarkOliveGreen,a);for(int i=0;i<=10;i++){g.DrawLine(Pens.DimGray,a.X+i*a.Width/10,a.Y,a.X+i*a.Width/10,a.Bottom);g.DrawLine(Pens.DimGray,a.X,a.Y+i*a.Height/10,a.Right,a.Y+i*a.Height/10);}foreach(var b in Rows(blocks,"Block")){if(b==null||N(b,"ZoneId")!=zoneId)continue;float bx=a.X+(float)N(b,"X")*s,by=a.Y+(float)N(b,"Y")*s,r=(float)N(b,"R")*s;if(b["Type"]?.GetValue<string>()=="Circle")g.FillEllipse(Brushes.Maroon,bx-r,by-r,2*r,2*r);else g.FillRectangle(Brushes.Maroon,bx,by,(float)N(b,"W")*s,(float)N(b,"H")*s);}
        if(mode.SelectedIndex==3)foreach(var o in world.Objects){float ox=a.X+o.X*s,oy=a.Y+o.Y*s;g.FillEllipse(ReferenceEquals(o,SelectedObject())?Brushes.White:Brushes.LightGreen,ox-2,oy-2,4,4);}
        if(mode.SelectedIndex==1 && showAll.Checked)foreach(var n in ZoneSpawns().Except(Current())){float px=a.X+(float)N(n,"X")*s,py=a.Y+(float)N(n,"Y")*s,r=(float)N(n,"Radius")*s;if(r>0)g.DrawEllipse(Pens.Gray,px-r,py-r,2*r,2*r);g.FillEllipse(Brushes.Gray,px-3,py-3,6,6);}
        foreach(var n in Current()){float px=a.X+(float)N(n,XKey)*s,py=a.Y+(float)N(n,YKey)*s,r=(float)N(n,"Radius")*s;if(r>0)g.DrawEllipse(Pens.Gold,px-r,py-r,2*r,2*r);g.FillEllipse(ReferenceEquals(n,Selected())?Brushes.White:mode.SelectedIndex==0?Brushes.DeepSkyBlue:Brushes.Gold,px-4,py-4,8,8);if(ReferenceEquals(n,Selected()))g.DrawString(RowText(n),Font,Brushes.White,px+7,py+7);} }
    bool Blocked(double px,double py)=>Rows(blocks,"Block").Any(b=>b!=null && N(b,"ZoneId")==zoneId && (b["Type"]?.GetValue<string>()=="Circle"?Math.Pow(px-N(b,"X"),2)+Math.Pow(py-N(b,"Y"),2)<=Math.Pow(N(b,"R"),2):px>=N(b,"X")&&px<=N(b,"X")+N(b,"W")&&py>=N(b,"Y")&&py<=N(b,"Y")+N(b,"H")));
    void Export(){try{string? bad=world.Validate();if(bad!=null)throw new InvalidDataException(bad);RebuildBlocks();foreach(var n in Rows(npc,"Npc").Concat(Rows(spawn,"Spawn")).Where(n=>n!=null&&N(n,"ZoneId")==zoneId).Append(layout)){var row=n!;bool start=ReferenceEquals(row,layout);double px=N(row,start?"SpawnX":"X"),py=N(row,start?"SpawnY":"Y");if(!double.IsFinite(px)||!double.IsFinite(py)||px<0||py<0||px>=world.WorldWidth||py>=world.WorldHeight||Blocked(px,py))throw new InvalidDataException($"좌표 또는 충돌 오류: {px}, {py}");}using var d=new FolderBrowserDialog();if(d.ShowDialog(this)!=DialogResult.OK)return;string output=Path.Combine(d.SelectedPath,"WorldEdit-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(Path.Combine(output,"Maps"));var opts=new JsonSerializerOptions{WriteIndented=true};if(!MapIo.Save(Path.Combine(output,"Maps",mapName),world,out string error))throw new IOException(error);File.WriteAllText(Path.Combine(output,"Block.json"),blocks.ToJsonString(opts));File.WriteAllText(Path.Combine(output,"Npc.json"),npc.ToJsonString(opts));File.WriteAllText(Path.Combine(output,"Spawn.json"),spawn.ToJsonString(opts));File.WriteAllText(Path.Combine(output,"Maps",layoutName),layout.ToJsonString(opts));WorldValidation.Check(sourceRoot,output,mapName);WorldWorkbookSync.Write(sourceRoot,output);lastOutputFolder=output;status.Text="JSON 및 World.xlsx 별도 저장 완료: "+output; }catch(Exception ex){MessageBox.Show(this,ex.Message,"검증 실패");}}
}
