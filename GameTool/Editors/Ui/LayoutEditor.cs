using System;
using System.IO;
using System.Collections.Generic;
using System.Drawing;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Forms;
namespace Game.Tool;
internal sealed class LayoutEditor : Form
{
    readonly string[] keys={"MiniMap","Combat","Top","Target","Info","Log","Tracker","Menu"};
    readonly ListBox list=new(){Dock=DockStyle.Left,Width=160};
    readonly PropertyGrid grid=new(){Dock=DockStyle.Right,Width=240};
    readonly Panel preview=new(){Dock=DockStyle.Fill,BackColor=Color.FromArgb(35,40,46)};
    int rw=1920,rh=1080; bool snap=true; string? dragging; PointF offset;
    readonly SizeF[] sizes={new(240,240),new(780,160),new(440,110),new(300,100),new(300,130),new(420,198),new(280,240),new(260,150)};
    readonly Stack<string> undo=new(), redo=new();
    readonly Dictionary<int,Image> art=new();
    bool resizing; float startScale, startDistance; PointF resizeOrigin;
    JsonObject root=new(); string? path; byte[]? loadedBytes; bool dirty;
    public LayoutEditor(string? initialPath = null){Text="GameTool | HUD 레이아웃";Width=1200;Height=760; var bar=new FlowLayoutPanel{Dock=DockStyle.Top,Height=72};
        void Add(string t,Action a){var b=new Button{Text=t,AutoSize=true};b.Click+=(_,_)=>{try{a();}catch(Exception ex){MessageBox.Show(this,ex.Message);}};bar.Controls.Add(b);}
        Add("설정 열기",Open);Add("기본 레이아웃 내보내기",ExportDefaults);Add("HUD 이미지 폴더",LoadArt);Add("실행 취소",()=>History(undo,redo));Add("다시 실행",()=>History(redo,undo));Add("다른 이름으로 저장",Save);Add("1920×1080",()=>Resolution(1920,1080));Add("1280×720",()=>Resolution(1280,720));Add("2560×1440",()=>Resolution(2560,1440));Add("격자 전환",()=>{snap=!snap;preview.Invalidate();});Add("축소",()=>ResizeSelected(-10));Add("확대",()=>ResizeSelected(10));Controls.Add(preview);Controls.Add(grid);Controls.Add(list);Controls.Add(bar);
        preview.Paint+=PaintPreview;preview.Resize+=(_,_)=>preview.Invalidate();preview.MouseDown+=BeginDrag;preview.MouseMove+=Drag;preview.MouseUp+=(_,_)=>{dragging=null;resizing=false;preview.Capture=false;};preview.MouseCaptureChanged+=(_,_)=>{if(!preview.Capture){dragging=null;resizing=false;}};
        foreach(var k in keys)list.Items.Add(k);list.SelectedIndexChanged+=(_,_)=>SelectItem();grid.PropertyValueChanged+=(_,_)=>{if(grid.SelectedObject is Entry e){Checkpoint();var h=Hud();h[e.Key+"X"]=e.X;h[e.Key+"Y"]=e.Y;h[e.Key+"Scale"]=e.Scale;if(e.Key=="Target"||e.Key=="Tracker")h[e.Key+"Manual"]=e.Manual;dirty=true;preview.Invalidate();}};
        FormClosing+=(_,e)=>{if(dirty&&MessageBox.Show(this,"저장하지 않은 변경을 버릴까요?","확인",MessageBoxButtons.YesNo)!=DialogResult.Yes)e.Cancel=true;};list.SelectedIndex=0;
        if (!string.IsNullOrWhiteSpace(initialPath) && File.Exists(initialPath))
            try { LoadPath(initialPath); } catch (Exception ex) { MessageBox.Show(this, ex.Message, "HUD 설정"); }
    }
    JsonObject Hud()=>root["HudLayout"] as JsonObject ?? throw new InvalidDataException("HudLayout missing");
    void ExportDefaults(){if(path==null)throw new InvalidOperationException("먼저 설정 파일을 여세요."); LayoutExport.Write(this,"HudLayout",Hud());}
    void Open(){if(dirty&&MessageBox.Show(this,"변경을 버릴까요?","확인",MessageBoxButtons.YesNo)!=DialogResult.Yes)return;using var d=new OpenFileDialog{Filter="EngineSettings.json|EngineSettings.json|JSON|*.json",InitialDirectory=path==null?null:Path.GetDirectoryName(path)};if(d.ShowDialog(this)!=DialogResult.OK)return;LoadPath(d.FileName);}
    void LoadPath(string file){var bytes=File.ReadAllBytes(file);var r=ClientSettingsStore.Parse(bytes);if(r["HudLayout"] is null)r["HudLayout"]=new JsonObject();if(r["HudLayout"] is not JsonObject)throw new InvalidDataException("Invalid HudLayout");root=r;path=file;loadedBytes=bytes;undo.Clear();redo.Clear();dirty=false;SelectItem();}
    void SelectItem(){if(path==null||list.SelectedItem is not string k){grid.SelectedObject=null;return;}var h=Hud();int N(string suffix,int fallback)=>h[k+suffix]?.GetValue<int>()??fallback;preview.Invalidate();grid.SelectedObject=new Entry(k){X=N("X",k=="MiniMap"||k=="Menu"?100:k=="Combat"?50:0),Y=N("Y",k=="MiniMap"||k=="Combat"||k=="Log"?100:k=="Target"||k=="Tracker"?20:0),Scale=N("Scale",100),Manual=h[k+"Manual"]?.GetValue<bool>()??false};}
    void Save()
    {
        if(path==null)throw new InvalidOperationException("먼저 설정 파일을 여세요.");
        using var d=new SaveFileDialog{Filter="JSON|*.json",FileName=Path.GetFileName(path),InitialDirectory=Path.GetDirectoryName(path)};
        if(d.ShowDialog(this)!=DialogResult.OK)return;
        string destination=Path.GetFullPath(d.FileName);
        bool same=string.Equals(destination,Path.GetFullPath(path),StringComparison.OrdinalIgnoreCase);
        byte[]? expected=same?loadedBytes:ClientSettingsStore.Read(destination);
        if(string.Equals(Path.GetFileName(destination),ClientSettingsStore.EngineFile,StringComparison.OrdinalIgnoreCase))
        {
            ClientSettingsStore.Save(Path.GetDirectoryName(destination)!,ClientSettingsStore.EngineFile,root,expected);
        }
        else
        {
            // Retain standalone export support, but do not overwrite a file edited after reading.
            if(!ClientSettingsStore.Same(ClientSettingsStore.Read(destination),expected))
                throw new IOException("설정 파일이 외부에서 변경되었습니다. 다시 읽어 주세요.");
            if(expected!=null)File.WriteAllBytes(destination+".gt34.bak",expected);
            var temp=destination+"."+Guid.NewGuid().ToString("N")+".tmp";
            try
            {
                File.WriteAllText(temp,root.ToJsonString(new JsonSerializerOptions{WriteIndented=true}));
                if(!ClientSettingsStore.Same(ClientSettingsStore.Read(destination),expected))
                    throw new IOException("설정 파일이 외부에서 변경되었습니다.");
                if(expected==null)File.Move(temp,destination,false);else File.Replace(temp,destination,null);
            }
            finally{if(File.Exists(temp))File.Delete(temp);}
        }
        path=destination;loadedBytes=File.ReadAllBytes(destination);dirty=false;
    }
    void Resolution(int w,int h){rw=w;rh=h;preview.Invalidate();}
    RectangleF Viewport(){float z=Math.Max(.001f,Math.Min((preview.ClientSize.Width-24f)/rw,(preview.ClientSize.Height-24f)/rh));return new RectangleF((preview.Width-rw*z)/2,(preview.Height-rh*z)/2,rw*z,rh*z);}
    int Read(string k,string suffix,int fallback)=>Math.Clamp(Hud()[k+suffix]?.GetValue<int>()??fallback,suffix=="Scale"?60:0,suffix=="Scale"?140:100);
    RectangleF ItemBounds(int i){var k=keys[i];var v=Viewport();float z=v.Width/rw,scale=Read(k,"Scale",100)/100f;float w=Math.Min(v.Width,sizes[i].Width*z*scale),h=Math.Min(v.Height,sizes[i].Height*z*scale);int x=Read(k,"X",i==0||i==7?100:i==1?50:0),y=Read(k,"Y",i==0||i==1||i==5?100:i==3||i==6?20:0);return new RectangleF(v.X+(v.Width-w)*x/100,v.Y+(v.Height-h)*y/100,w,h);}
    void PaintPreview(object? sender,PaintEventArgs e){var g=e.Graphics;var v=Viewport();g.FillRectangle(Brushes.DarkSlateGray,v);if(path==null){g.DrawString("먼저 설정 파일을 여세요.",Font,Brushes.White,v.Location);return;}using var guide=new Pen(Color.FromArgb(65,Color.White));if(snap)for(int i=1;i<20;i++){float x=v.X+v.Width*i/20,y=v.Y+v.Height*i/20;g.DrawLine(guide,x,v.Top,x,v.Bottom);g.DrawLine(guide,v.Left,y,v.Right,y);}using var fill=new SolidBrush(Color.FromArgb(210,30,36,43));using var normal=new Pen(Color.Silver);using var selected=new Pen(Color.Gold,2);using var warning=new Pen(Color.OrangeRed,2);for(int i=0;i<keys.Length;i++){var b=ItemBounds(i);g.FillRectangle(fill,b);if(art.TryGetValue(i,out var img)){float z=Math.Min(b.Width/img.Width,b.Height/img.Height);float w=img.Width*z,h=img.Height*z;g.DrawImage(img,b.X+(b.Width-w)/2,b.Y+(b.Height-h)/2,w,h);}g.DrawRectangle(list.SelectedIndex==i?selected:normal,b.X,b.Y,b.Width,b.Height);g.DrawString(keys[i],Font,Brushes.White,b.X+3,b.Y+3);if(list.SelectedIndex==i)g.FillRectangle(Brushes.Gold,ResizeHandleBounds(b));}for(int i=0;i<keys.Length;i++)for(int j=i+1;j<keys.Length;j++){var a=ItemBounds(i);var b=ItemBounds(j);var r=RectangleF.Intersect(a,b);if(r.Width*r.Height>Math.Min(a.Width*a.Height,b.Width*b.Height)*.15f)g.DrawRectangle(warning,r.X,r.Y,r.Width,r.Height);}}
    void BeginDrag(object? sender,MouseEventArgs e){if(path==null||e.Button!=MouseButtons.Left)return;int selected=list.SelectedIndex;if(selected>=0&&ResizeHandleBounds(ItemBounds(selected)).Contains(e.Location)){Checkpoint();var b=ItemBounds(selected);dragging=keys[selected];resizing=true;resizeOrigin=b.Location;startScale=Read(dragging,"Scale",100);startDistance=Math.Max(1,Distance(e.Location,resizeOrigin));preview.Capture=true;return;}for(int i=keys.Length-1;i>=0;i--){var b=ItemBounds(i);if(!b.Contains(e.Location))continue;Checkpoint();list.SelectedIndex=i;dragging=keys[i];offset=new PointF(e.X-b.X,e.Y-b.Y);preview.Capture=true;break;}}
    void Drag(object? sender,MouseEventArgs e){if(dragging==null||!preview.Capture)return;if(resizing){Hud()[dragging+"Scale"]=Math.Clamp((int)Math.Round(startScale*Distance(e.Location,resizeOrigin)/startDistance),60,140);dirty=true;SelectItem();return;}int i=Array.IndexOf(keys,dragging);var v=Viewport();var b=ItemBounds(i);int P(float n,float d){int p=d<=0?0:Math.Clamp((int)Math.Round(n/d*100),0,100);return snap?Math.Clamp((int)Math.Round(p/5.0)*5,0,100):p;}var h=Hud();h[dragging+"X"]=P(e.X-offset.X-v.X,v.Width-b.Width);h[dragging+"Y"]=P(e.Y-offset.Y-v.Y,v.Height-b.Height);if(i==3||i==6)h[dragging+"Manual"]=true;dirty=true;SelectItem();}
    void ResizeSelected(int delta){if(path==null||list.SelectedItem is not string k)return;Checkpoint();Hud()[k+"Scale"]=Math.Clamp(Read(k,"Scale",100)+delta,60,140);dirty=true;SelectItem();}
    static RectangleF ResizeHandleBounds(RectangleF b)=>new(b.Right-9,b.Bottom-9,9,9);
    static float Distance(PointF a,PointF b)=>MathF.Sqrt((a.X-b.X)*(a.X-b.X)+(a.Y-b.Y)*(a.Y-b.Y));
    void Checkpoint(){undo.Push(root.ToJsonString());redo.Clear();}
    void History(Stack<string> from,Stack<string> to){if(path==null||dragging!=null||from.Count==0)return;to.Push(root.ToJsonString());root=(JsonObject)JsonNode.Parse(from.Pop())!;dirty=true;SelectItem();}
    void LoadArt(){using var d=new FolderBrowserDialog{Description="GameViewer/Assets/hud 폴더 선택"};if(d.ShowDialog(this)!=DialogResult.OK)return;var next=new Dictionary<int,Image>();try{foreach(var pair in new (int Index,string File)[]{(1,"hud_frame.png"),(2,"hud_top.png"),(7,"hud_menu.png")}){var f=Path.Combine(d.SelectedPath,pair.File);if(!File.Exists(f))continue;using var source=Image.FromFile(f);next.Add(pair.Index,new Bitmap(source));}if(next.Count==0)throw new InvalidDataException("HUD 이미지가 없습니다.");}catch{foreach(var image in next.Values)image.Dispose();throw;}foreach(var image in art.Values)image.Dispose();art.Clear();foreach(var pair in next)art.Add(pair.Key,pair.Value);preview.Invalidate();}
    protected override void Dispose(bool disposing){if(disposing){foreach(var image in art.Values)image.Dispose();art.Clear();}base.Dispose(disposing);}
    sealed class Entry{internal string Key{get;}public Entry(string key)=>Key=key;int x,y,scale=100;public int X{get=>x;set=>x=Math.Clamp(value,0,100);}public int Y{get=>y;set=>y=Math.Clamp(value,0,100);}public int Scale{get=>scale;set=>scale=Math.Clamp(value,60,140);}public bool Manual{get;set;}}
}
