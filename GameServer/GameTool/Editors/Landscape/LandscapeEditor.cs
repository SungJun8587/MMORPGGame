using System;
using System.IO;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Windows.Forms;
using Game.MapCore;
namespace Game.Tool;
internal sealed class LandscapeEditor : Form
{
    readonly string data;
    readonly Panel canvas = new() { Dock=DockStyle.Fill, BackColor=Color.FromArgb(25,29,34) };
    readonly Label status = new() { Dock=DockStyle.Bottom, Height=40 };
    readonly NumericUpDown zoom = new() { Minimum=100, Maximum=300, Value=100, Increment=5, Width=65 };
    LandscapeRegion region = new();
    Bitmap? source;
    PointF offset;
    Point last;
    bool dragging;
    public LandscapeEditor(string gameData)
    {
        data=gameData; Text="GameTool | Zone1 경관 편집"; Width=1200; Height=800;
        var bar=new FlowLayoutPanel { Dock=DockStyle.Top, Height=80 };
        void Add(string title, Action action) { var b=new Button { Text=title, AutoSize=true }; b.Click+=(_,_)=>{try{action();}catch(Exception ex){MessageBox.Show(this,ex.Message,"경관 편집 오류");}}; bar.Controls.Add(b); }
        Add("PNG/JPEG 열기", Import); Add("배치 초기화",()=>{offset=PointF.Empty;zoom.Value=100;canvas.Invalidate();}); Add("청크 내보내기", Export);
        bar.Controls.Add(new Label {Text="이미지 확대 %",AutoSize=true}); bar.Controls.Add(zoom);
        Add("월드 영역 설정", Configure); Add("레이어 관리", ManageLayers); Add("기존 청크 검사/교체", () => { using var dialog = new ChunkInspector(data); dialog.ShowDialog(this); });
        zoom.ValueChanged+=(_,_)=>{Clamp();canvas.Invalidate();};
        canvas.Paint+=(_,e)=>{var r=Viewport(); if(r.Width<=0||r.Height<=0)return; e.Graphics.FillRectangle(Brushes.Black,r); if(source!=null){var state=e.Graphics.Save();e.Graphics.SetClip(r);e.Graphics.TranslateTransform(r.X,r.Y);e.Graphics.ScaleTransform(r.Width/PixelWidth,r.Height/PixelHeight);DrawImage(e.Graphics);e.Graphics.Restore(state);} using var pen=new Pen(Color.Gold); for(int i=0;i<region.Count;i++){var b=region.Bounds(i);e.Graphics.DrawRectangle(pen,r.X+(b.X-region.X)*r.Width/region.Width,r.Y+(b.Y-region.Y)*r.Height/region.Height,b.Width*r.Width/region.Width,b.Height*r.Height/region.Height);} };
        canvas.MouseDown+=(_,e)=>{if(e.Button==MouseButtons.Left&&source!=null&&Viewport().Contains(e.Location)){dragging=true;last=e.Location;canvas.Capture=true;}};
        canvas.MouseMove+=(_,e)=>{if(!dragging)return;var r=Viewport();if(r.Width<=0)return;offset.X+=(e.X-last.X)*PixelWidth/r.Width;offset.Y+=(e.Y-last.Y)*PixelHeight/r.Height;last=e.Location;Clamp();canvas.Invalidate();};
        canvas.MouseUp+=(_,_)=>{dragging=false;canvas.Capture=false;}; canvas.MouseCaptureChanged+=(_,_)=>dragging=false;canvas.Resize+=(_,_)=>canvas.Invalidate();
        Controls.Add(canvas);Controls.Add(status);Controls.Add(bar);status.Text=$"Zone1 | 월드 ({region.X},{region.Y}) | {PixelWidth}×{PixelHeight} | {region.Count} chunks";
    }
    void ManageLayers()
    {
        string root=Path.Combine(Game.MapCore.MapAssetPaths.Resolve(data),"Zone1","Ground");
        Directory.CreateDirectory(root);
        string path=Path.Combine(root,"Layers.json");
        using var f=new Form{Text="경관 레이어 관리 (JSON)",Width=680,Height=520,StartPosition=FormStartPosition.CenterParent};
        var edit=new TextBox{Multiline=true,Dock=DockStyle.Fill,ScrollBars=ScrollBars.Both,WordWrap=false,Text=File.Exists(path)?File.ReadAllText(path):"{\r\n  \"Version\": 1,\r\n  \"Layers\": []\r\n}"};
        var save=new Button{Text="검증 및 저장",Dock=DockStyle.Bottom,Height=36};
        f.Controls.Add(edit);f.Controls.Add(save);
        save.Click+=(_,_)=>{
            string stage=Path.Combine(root,".validate-"+Guid.NewGuid().ToString("N"));
            try {
                Directory.CreateDirectory(stage);File.WriteAllText(Path.Combine(stage,"Layers.json"),edit.Text);
                var catalog=LandscapeCatalog.Load(stage);
                foreach(var layer in catalog.Layers){
                    string dir=LandscapeCatalog.DirectoryFor(root,layer);
                    if(!File.Exists(Path.Combine(dir,"Landscape.json")))throw new InvalidDataException("Missing manifest: "+dir);
                    var r=LandscapeRegion.Load(dir);
                    for(int k=0;k<r.Count;k++){using var img=Image.FromFile(r.ChunkPath(dir,k));if(!r.ValidSize(k,img.Width,img.Height))throw new InvalidDataException("Invalid chunk: "+r.ChunkPath(dir,k));}
                }
                if(MessageBox.Show(f,"레이어 목록을 저장할까요? 기존 PNG는 삭제하지 않습니다.","확인",MessageBoxButtons.YesNo)!=DialogResult.Yes)return;
                if(File.Exists(path))File.Copy(path,path+".gt07e.bak",true);
                File.Move(Path.Combine(stage,"Layers.json"),path,true);f.Close();
            }catch(Exception ex){MessageBox.Show(f,ex.Message,"검증 실패");}
            finally{if(Directory.Exists(stage))Directory.Delete(stage,true);}
        };
        f.ShowDialog(this);
    }
    int PixelWidth=>region.Width*region.PixelsPerUnit;
    int PixelHeight=>region.Height*region.PixelsPerUnit;
    void Configure(){using var dialog=new Form{Text="Zone1 월드 영역",Width=340,Height=300,StartPosition=FormStartPosition.CenterParent};var panel=new FlowLayoutPanel{Dock=DockStyle.Fill,FlowDirection=FlowDirection.TopDown,WrapContents=false};
        NumericUpDown Field(string name,int value,int min,int max){panel.Controls.Add(new Label{Text=name,AutoSize=true});var n=new NumericUpDown{Minimum=min,Maximum=max,Value=value};panel.Controls.Add(n);return n;}
        var x=Field("X",region.X,0,499);var y=Field("Y",region.Y,0,499);var w=Field("Width",region.Width,1,500);var h=Field("Height",region.Height,1,500);var ok=new Button{Text="적용",DialogResult=DialogResult.OK};panel.Controls.Add(ok);dialog.Controls.Add(panel);dialog.AcceptButton=ok;dialog.Height=380;
        if(dialog.ShowDialog(this)!=DialogResult.OK)return;var next=new LandscapeRegion{X=(int)x.Value,Y=(int)y.Value,Width=(int)w.Value,Height=(int)h.Value};next.Validate();region=next;offset=PointF.Empty;zoom.Value=100;canvas.Invalidate();status.Text=$"월드 ({region.X},{region.Y}) {region.Width}×{region.Height} | {region.Count} chunks";
    }
    RectangleF Viewport(){float s=Math.Max(0,Math.Min((canvas.Width-24f)/PixelWidth,(canvas.Height-24f)/PixelHeight));return new RectangleF((canvas.Width-PixelWidth*s)/2,(canvas.Height-PixelHeight*s)/2,PixelWidth*s,PixelHeight*s);}
    SizeF ImageSize(){if(source==null)return SizeF.Empty;float s=Math.Max((float)PixelWidth/source.Width,(float)PixelHeight/source.Height)*(float)zoom.Value/100;return new SizeF(source.Width*s,source.Height*s);}
    void Clamp(){var s=ImageSize();offset.X=Math.Clamp(offset.X,-Math.Max(0,(s.Width-PixelWidth)/2),Math.Max(0,(s.Width-PixelWidth)/2));offset.Y=Math.Clamp(offset.Y,-Math.Max(0,(s.Height-PixelHeight)/2),Math.Max(0,(s.Height-PixelHeight)/2));}
    void DrawImage(Graphics g){if(source==null)return;var s=ImageSize();g.InterpolationMode=InterpolationMode.HighQualityBicubic;g.DrawImage(source,new RectangleF((PixelWidth-s.Width)/2+offset.X,(PixelHeight-s.Height)/2+offset.Y,s.Width,s.Height));}
    void Import(){using var d=new OpenFileDialog{Filter="Images|*.png;*.jpg;*.jpeg"};if(d.ShowDialog(this)!=DialogResult.OK)return;using var img=Image.FromFile(d.FileName);if(img.Width>8192||img.Height>8192)throw new InvalidDataException("최대 8192×8192");var next=new Bitmap(img);source?.Dispose();source=next;offset=PointF.Empty;zoom.Value=100;canvas.Invalidate();status.Text=$"원본 {source.Width}×{source.Height} → {PixelWidth}×{PixelHeight}";}
    void Export(){if(source==null)throw new InvalidOperationException("이미지를 먼저 여세요.");if(!Directory.Exists(Game.MapCore.MapAssetPaths.Resolve(data)))throw new DirectoryNotFoundException("GameData를 선택하세요.");var target=Path.Combine(Game.MapCore.MapAssetPaths.Resolve(data),"Zone1","Ground");using var d=new FolderBrowserDialog{Description="청크 출력 폴더 선택 (검토용 별도 폴더 권장)",SelectedPath=Directory.Exists(target)?target:data};if(d.ShowDialog(this)!=DialogResult.OK)return;var dir=d.SelectedPath;if(Directory.GetFileSystemEntries(dir).Length!=0)throw new IOException("빈 출력 폴더를 선택하세요.");for(int i=0;i<region.Count;i++)if(File.Exists(region.ChunkPath(dir,i))){MessageBox.Show(this,"기존 청크가 있습니다. 빈 폴더에 내보낸 후 백업하고 교체하세요.");return;}using var full=new Bitmap(PixelWidth,PixelHeight,PixelFormat.Format32bppArgb);using(var g=Graphics.FromImage(full)){g.Clear(Color.Transparent);DrawImage(g);}var stage=Path.Combine(dir,".landscape-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(stage);try{for(int i=0;i<region.Count;i++){var b=region.Bounds(i);var r=new Rectangle((int)((b.X-region.X)*region.PixelsPerUnit),(int)((b.Y-region.Y)*region.PixelsPerUnit),(int)(b.Width*region.PixelsPerUnit),(int)(b.Height*region.PixelsPerUnit));using var chunk=full.Clone(r,PixelFormat.Format32bppArgb);chunk.Save(region.ChunkPath(stage,i),ImageFormat.Png);}for(int i=0;i<region.Count;i++)File.Move(region.ChunkPath(stage,i),region.ChunkPath(dir,i));region.Save(dir);status.Text="청크 내보내기 완료: "+dir;}finally{Directory.Delete(stage,true);}}
    protected override void Dispose(bool disposing){if(disposing)source?.Dispose();base.Dispose(disposing);}
}
