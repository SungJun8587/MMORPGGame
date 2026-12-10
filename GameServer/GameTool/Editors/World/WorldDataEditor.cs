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
    readonly string sourceRoot;
    readonly NumericUpDown scale = new() { Minimum=0.1m, Maximum=10, DecimalPlaces=2, Increment=0.1m, Width=70 };
    readonly NumericUpDown rotation = new() { Minimum=-360, Maximum=360, DecimalPlaces=1, Width=70 };
    readonly CheckBox paintBlock = new() { Text="차단", Checked=true, AutoSize=true };
    readonly ListBox list = new() { Dock=DockStyle.Fill };
    readonly Panel canvas = new() { Dock=DockStyle.Fill, BackColor=Color.FromArgb(32,42,35) };
    readonly ComboBox mode = new() { DropDownStyle=ComboBoxStyle.DropDownList, Width=120 };
    readonly Label status = new() { Dock=DockStyle.Bottom, Height=36 };
    readonly NumericUpDown x = Number(), y = Number();
    bool updating, dragging;
    static NumericUpDown Number()=>new() { Minimum=0, Maximum=499.99m, DecimalPlaces=2, Width=90 };
    static JsonObject LoadJson(string p)=>JsonNode.Parse(File.ReadAllText(p))!.AsObject();
    static double N(JsonNode n,string k)=>n[k]?.GetValue<double>()??0;
    static JsonArray Rows(JsonObject n,string k)=>n[k]!.AsArray();
    public WorldDataEditor(string root)
    {
        sourceRoot=Path.GetFullPath(root);
        npc=LoadJson(Path.Combine(root,"Npc.json")); spawn=LoadJson(Path.Combine(root,"Spawn.json")); blocks=LoadJson(Path.Combine(root,"Block.json")); layout=LoadJson(Path.Combine(root,"Maps","zone1.layout.json"));
        var map=LoadJson(Path.Combine(root,"Maps","zone1.map.json"));
        world=MapIo.Load(Path.Combine(root,"Maps","zone1.map.json"),out string error) ?? throw new InvalidDataException(error);
        if(N(map,"WorldWidth")!=500 || N(map,"WorldHeight")!=500 || N(layout,"WorldWidth")!=500 || N(layout,"WorldHeight")!=500) throw new InvalidDataException("Zone1 500×500 맵과 서버 설정이 필요합니다.");
        Text="GameTool | Zone1 월드 데이터"; Width=1100; Height=800; MinimumSize=new Size(720,500);
        var bar=new FlowLayoutPanel { Dock=DockStyle.Top, Height=76 };
        mode.Items.AddRange(new object[]{"NPC","몬스터 / 보스","시작 위치","오브젝트","충돌 타일"}); mode.SelectedIndex=0;
        bar.Controls.Add(mode); bar.Controls.Add(new Label{Text="X",AutoSize=true}); bar.Controls.Add(x); bar.Controls.Add(new Label{Text="Y",AutoSize=true}); bar.Controls.Add(y);
        var save=new Button{Text="검증 및 별도 폴더 저장",AutoSize=true}; bar.Controls.Add(save); bar.Controls.Add(new Label{Text="Scale",AutoSize=true}); bar.Controls.Add(scale); bar.Controls.Add(new Label{Text="Rotation",AutoSize=true}); bar.Controls.Add(rotation); bar.Controls.Add(paintBlock);
        scale.ValueChanged+=(_,_)=>ApplyObject(); rotation.ValueChanged+=(_,_)=>ApplyObject();
        var split=new SplitContainer{Dock=DockStyle.Fill,SplitterDistance=250}; split.Panel1.Controls.Add(list); split.Panel2.Controls.Add(canvas); Controls.Add(split); Controls.Add(status); Controls.Add(bar);
        mode.SelectedIndexChanged+=(_,_)=>RefreshList(); list.SelectedIndexChanged+=(_,_)=>SelectRow(); x.ValueChanged+=(_,_)=>Apply(); y.ValueChanged+=(_,_)=>Apply();
        canvas.Paint+=(_,e)=>Draw(e.Graphics); canvas.Resize+=(_,_)=>canvas.Invalidate();
        canvas.MouseDown+=(_,e)=>{if(e.Button==MouseButtons.Left && Area().Contains(e.Location)){ if(mode.SelectedIndex==4){PaintCell(e.Location);return;} dragging=true; canvas.Capture=true; MoveSelection(e.Location); }};
        canvas.MouseMove+=(_,e)=>{if(dragging) MoveSelection(e.Location);}; canvas.MouseUp+=(_,_)=>{dragging=false;canvas.Capture=false;}; canvas.MouseCaptureChanged+=(_,_)=>dragging=false;
        save.Click+=(_,_)=>Export(); RefreshList();
    }
    JsonNode[] Current()=>mode.SelectedIndex>=3?Array.Empty<JsonNode>():mode.SelectedIndex==2?new JsonNode[]{layout}:Rows(mode.SelectedIndex==0?npc:spawn,mode.SelectedIndex==0?"Npc":"Spawn").Where(n=>n!=null && N(n,"ZoneId")==1).Select(n=>n!).ToArray();
    JsonNode? Selected()=>list.SelectedIndex>=0 && list.SelectedIndex<Current().Length?Current()[list.SelectedIndex]:null;
    string XKey=>mode.SelectedIndex==2?"SpawnX":"X"; string YKey=>mode.SelectedIndex==2?"SpawnY":"Y";
    void RefreshList(){list.Items.Clear(); scale.Enabled=rotation.Enabled=mode.SelectedIndex==3; paintBlock.Enabled=mode.SelectedIndex==4; if(mode.SelectedIndex==3) foreach(var o in world.Objects) list.Items.Add(o.Template); foreach(var n in Current()) list.Items.Add(mode.SelectedIndex==0?$"{n["Id"]} {n["Name"]}":mode.SelectedIndex==1?$"Monster {n["MonsterId"]} × {n["Count"]}":"캐릭터 시작 위치"); if(list.Items.Count>0)list.SelectedIndex=0; canvas.Invalidate();}
    MapObject? SelectedObject()=>mode.SelectedIndex==3 && list.SelectedIndex>=0 && list.SelectedIndex<world.Objects.Count?world.Objects[list.SelectedIndex]:null;
    void SelectRow(){if(SelectedObject() is MapObject o){updating=true;try{x.Value=Math.Clamp((decimal)o.X,0,x.Maximum);y.Value=Math.Clamp((decimal)o.Y,0,y.Maximum);scale.Value=Math.Clamp((decimal)o.Scale,scale.Minimum,scale.Maximum);rotation.Value=Math.Clamp((decimal)o.Rotation,rotation.Minimum,rotation.Maximum);}finally{updating=false;}canvas.Invalidate();return;}var n=Selected(); if(n==null)return; updating=true; try{x.Value=Math.Clamp((decimal)N(n,XKey),x.Minimum,x.Maximum);y.Value=Math.Clamp((decimal)N(n,YKey),y.Minimum,y.Maximum);}finally{updating=false;} canvas.Invalidate();}
    void ApplyObject(){if(updating || SelectedObject() is not MapObject o)return; o.X=(float)x.Value;o.Y=(float)y.Value;o.Scale=(float)scale.Value;o.Rotation=(float)rotation.Value;RebuildBlocks();canvas.Invalidate();}
    void Apply(){if(mode.SelectedIndex==3){ApplyObject();return;}if(updating || Selected() is not JsonNode n)return; n[XKey]=(double)x.Value;n[YKey]=(double)y.Value;status.Text="편집 중 — 원본은 변경되지 않았습니다.";canvas.Invalidate();}
    RectangleF Area(){float s=Math.Max(1,Math.Min(canvas.Width,canvas.Height)-24);return new RectangleF((canvas.Width-s)/2,(canvas.Height-s)/2,s,s);}
    void MoveSelection(Point p){if(Selected()==null && SelectedObject()==null)return;var a=Area(); updating=true;try{x.Value=Math.Clamp((decimal)((p.X-a.X)*500/a.Width),0,x.Maximum);y.Value=Math.Clamp((decimal)((p.Y-a.Y)*500/a.Height),0,y.Maximum);}finally{updating=false;}Apply();}
    void PaintCell(Point p){var a=Area();int ix=(int)((p.X-a.X)*world.Width/a.Width),iy=(int)((p.Y-a.Y)*world.Height/a.Height);if(ix<0||iy<0||ix>=world.Width||iy>=world.Height)return;world.Blocked[iy*world.Width+ix]=(byte)(paintBlock.Checked?1:0);RebuildBlocks();status.Text="추가 차단 수정 (지형 자체 차단은 유지)";canvas.Invalidate();}
    void RebuildBlocks(){var rows=Rows(blocks,"Block");for(int i=rows.Count-1;i>=0;i--)if(rows[i] is JsonNode n && N(n,"ZoneId")==1)rows.RemoveAt(i);foreach(var b in BlockExport.BuildBlocks(world))rows.Add(new JsonObject{["ZoneId"]=1,["Type"]=b.Type,["X"]=b.X,["Y"]=b.Y,["W"]=b.W,["H"]=b.H,["R"]=b.R});}
    void Draw(Graphics g){var a=Area();float s=a.Width/500;g.FillRectangle(Brushes.DarkOliveGreen,a);for(int i=0;i<=500;i+=50){g.DrawLine(Pens.DimGray,a.X+i*s,a.Y,a.X+i*s,a.Bottom);g.DrawLine(Pens.DimGray,a.X,a.Y+i*s,a.Right,a.Y+i*s);}foreach(var b in Rows(blocks,"Block")){if(b==null||N(b,"ZoneId")!=1)continue;float bx=a.X+(float)N(b,"X")*s,by=a.Y+(float)N(b,"Y")*s,r=(float)N(b,"R")*s;if(b["Type"]?.GetValue<string>()=="Circle")g.FillEllipse(Brushes.Maroon,bx-r,by-r,2*r,2*r);else g.FillRectangle(Brushes.Maroon,bx,by,(float)N(b,"W")*s,(float)N(b,"H")*s);}
        if(mode.SelectedIndex==3)foreach(var o in world.Objects){float ox=a.X+o.X*s,oy=a.Y+o.Y*s;g.FillEllipse(ReferenceEquals(o,SelectedObject())?Brushes.White:Brushes.LightGreen,ox-2,oy-2,4,4);}
        foreach(var n in Current()){float px=a.X+(float)N(n,XKey)*s,py=a.Y+(float)N(n,YKey)*s,r=(float)N(n,"Radius")*s;if(r>0)g.DrawEllipse(Pens.Gold,px-r,py-r,2*r,2*r);g.FillEllipse(ReferenceEquals(n,Selected())?Brushes.White:Brushes.Gold,px-4,py-4,8,8);} }
    bool Blocked(double px,double py)=>Rows(blocks,"Block").Any(b=>b!=null && N(b,"ZoneId")==1 && (b["Type"]?.GetValue<string>()=="Circle"?Math.Pow(px-N(b,"X"),2)+Math.Pow(py-N(b,"Y"),2)<=Math.Pow(N(b,"R"),2):px>=N(b,"X")&&px<=N(b,"X")+N(b,"W")&&py>=N(b,"Y")&&py<=N(b,"Y")+N(b,"H")));
    void Export(){try{string? bad=world.Validate();if(bad!=null)throw new InvalidDataException(bad);RebuildBlocks();foreach(var n in Rows(npc,"Npc").Concat(Rows(spawn,"Spawn")).Where(n=>n!=null&&N(n,"ZoneId")==1).Append(layout)){var row=n!;bool start=ReferenceEquals(row,layout);double px=N(row,start?"SpawnX":"X"),py=N(row,start?"SpawnY":"Y");if(!double.IsFinite(px)||!double.IsFinite(py)||px<0||py<0||px>=500||py>=500||Blocked(px,py))throw new InvalidDataException($"좌표 또는 충돌 오류: {px}, {py}");}using var d=new FolderBrowserDialog();if(d.ShowDialog(this)!=DialogResult.OK)return;string output=Path.Combine(d.SelectedPath,"WorldEdit-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(Path.Combine(output,"Maps"));var opts=new JsonSerializerOptions{WriteIndented=true};if(!MapIo.Save(Path.Combine(output,"Maps","zone1.map.json"),world,out string error))throw new IOException(error);File.WriteAllText(Path.Combine(output,"Block.json"),blocks.ToJsonString(opts));File.WriteAllText(Path.Combine(output,"Npc.json"),npc.ToJsonString(opts));File.WriteAllText(Path.Combine(output,"Spawn.json"),spawn.ToJsonString(opts));File.WriteAllText(Path.Combine(output,"Maps","zone1.layout.json"),layout.ToJsonString(opts));WorldValidation.Check(sourceRoot,output);WorldWorkbookSync.Write(sourceRoot,output);status.Text="JSON 및 World.xlsx 별도 저장 완료: "+output; }catch(Exception ex){MessageBox.Show(this,ex.Message,"검증 실패");}}
}
