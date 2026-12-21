using System;
using System.IO;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using System.Text.Json.Nodes;
using System.Diagnostics;
using System.Collections.Generic;
using System.Linq;
namespace Game.Tool;
internal sealed class RoadDesignDialog : Form
{
    readonly string dir, source;
    readonly JsonObject design;
    readonly JsonArray paths;
    readonly List<PointF> draft = new();
    readonly Panel canvas = new() { Dock = DockStyle.Fill, BackColor = Color.FromArgb(65,90,45) };
    readonly NumericUpDown width = new() { Minimum=1, Maximum=100, Value=14, DecimalPlaces=1 };
    readonly Label status = new() { Dock=DockStyle.Bottom, Height=32 };
    readonly List<(PointF point,float width)> anchors = new();
    float scale=1, offsetX, offsetY;
    Image? worldImage;
    readonly CheckBox showRoads = new() { Text="경로 표시", Checked=true, AutoSize=true };
    readonly List<(PointF point,string state)> conflicts = new();
    bool busy;
    string? lastOutput;
    string? bakedDesign;
    readonly string mapFile;
    readonly string landscapeFile;
    Image? bakedImage;
    RectangleF bakedBounds;
    static Image LoadImage(string file) { using var stream=File.OpenRead(file); using var image=Image.FromStream(stream); return new Bitmap(image); }
    void LoadWorld(){using var d=new OpenFileDialog{Filter="월드맵 이미지|*.png;*.jpg;*.jpeg;*.bmp"};if(d.ShowDialog(this)!=DialogResult.OK)return;var next=LoadImage(d.FileName);if(next.Width!=next.Height){next.Dispose();throw new InvalidOperationException("Zone1 전체 500×500 월드 영역을 나타내는 정사각형 이미지가 필요합니다.");}worldImage?.Dispose();worldImage=next;canvas.Invalidate();}
    protected override void Dispose(bool disposing){if(disposing){worldImage?.Dispose();bakedImage?.Dispose();}base.Dispose(disposing);}

    float? snappedWidth;
    static PointF Point(JsonNode? n) => new((float)n![0]!.GetValue<double>(),(float)n[1]!.GetValue<double>());
    static JsonArray Node(PointF p) => new(JsonValue.Create(p.X),JsonValue.Create(p.Y));
    public RoadDesignDialog(string data)
    {
        dir=Path.Combine(Path.GetDirectoryName(Path.GetFullPath(data))!,"GameTool","Scripts","Map","Zone1Roads");
        if (!Directory.Exists(dir)) throw new DirectoryNotFoundException("Zone1 도로 스크립트 폴더를 찾을 수 없습니다: " + dir);
        source=Path.Combine(dir,"RoadPaths.json");
        mapFile=Path.Combine(data,"Maps","zone1.map.json");
        landscapeFile=Path.Combine(Path.GetDirectoryName(Path.GetFullPath(data))!,"GameViewer","Assets","Maps","Zone1","Ground","ZR02VisualRoad","Landscape.json");
        var map=JsonNode.Parse(File.ReadAllText(mapFile))!;
        if(map["ZoneId"]!.GetValue<int>()!=1 || map["Width"]!.GetValue<int>()*map["TileSize"]!.GetValue<int>()!=500 || map["Height"]!.GetValue<int>()*map["TileSize"]!.GetValue<int>()!=500)throw new InvalidOperationException("Zone1 좌표 범위 불일치");
        design=JsonNode.Parse(File.ReadAllText(source))!.AsObject(); paths=design["paths"]!.AsArray();
        var junction=Path.Combine(dir,"Junctions.json");
        if(File.Exists(junction)) foreach(var j in JsonNode.Parse(File.ReadAllText(junction))!["junctions"]!.AsArray()) anchors.Add((Point(j!["center"]),(float)j["width"]!.GetValue<double>()));
        Text="Zone1 Road Designer"; Width=1100; Height=850;
        var bar=new FlowLayoutPanel { Dock=DockStyle.Top, Height=110 };
        void Add(string text,Action action) { var b=new Button { Text=text, AutoSize=true }; b.Click+=(_,_)=>{try{action();}catch(Exception e){MessageBox.Show(this,e.Message);}};bar.Controls.Add(b); }
        bar.Controls.Add(new Label { Text="폭 (world)", AutoSize=true });bar.Controls.Add(width);
        Add("월드맵 열기",LoadWorld);bar.Controls.Add(showRoads);showRoads.CheckedChanged+=(_,_)=>canvas.Invalidate(); Add("충돌 검사",Audit); Add("연결 검사",ReviewNetwork); Add("점 취소",()=>{if(busy)return;if(draft.Count>0)draft.RemoveAt(draft.Count-1);if(draft.Count==0){snappedWidth=null;width.Enabled=true;}canvas.Invalidate();});
        Add("신규 길 확정",Commit); Add("초안 저장",()=>Save()); Add("청크 생성",Bake); Add("청크 적용",()=>Deploy(false)); Add("백업 복원",()=>Deploy(true));
        Controls.Add(canvas);Controls.Add(bar);Controls.Add(status);
        canvas.Paint+=PaintMap;canvas.Resize+=(_,_)=>canvas.Invalidate();
        canvas.MouseClick+=(_,e)=>{if(busy||e.Button!=MouseButtons.Left)return;var p=new PointF((e.X-offsetX)/scale,(e.Y-offsetY)/scale);if(p.X<0||p.Y<0||p.X>=500||p.Y>=500)return;var hit=Snap(p);if(hit.HasValue){p=hit.Value.point;if(draft.Count==0){snappedWidth=hit.Value.width;width.Value=Math.Clamp((decimal)snappedWidth.Value,width.Minimum,width.Maximum);width.Enabled=false;}else if(Math.Abs((float)width.Value-hit.Value.width)>.01f){status.Text="접속 폭 불일치: 동일 폭의 길에 연결하세요.";return;}}draft.Add(p);status.Text=$"{p.X:F1}, {p.Y:F1} / {(hit.HasValue?"SNAP":"free")}";canvas.Invalidate();};
        status.Text="클릭으로 경로 추가. 기존 경로 또는 접속점 12px 이내 자동 스냅.";
    }
    IEnumerable<(PointF[] pts,float w)> Roads()=>paths.OfType<JsonObject>().Select(p=>(Sample(p),(float)p["width"]!.GetValue<double>()));
    static PointF[] Sample(JsonNode p){var pts=p["points"]!.AsArray().Select(Point).ToArray();if(p["smooth"]?.GetValue<bool>()==false)return pts;var result=new List<PointF>();for(int i=0;i<pts.Length-1;i++){var a=pts[Math.Max(0,i-1)];var b=pts[i];var c=pts[i+1];var d=pts[Math.Min(pts.Length-1,i+2)];int n=Math.Max(2,(int)Math.Ceiling(Dist(b,c)*2));for(int j=0;j<n;j++){float t=(float)j/n;float F(float A,float B,float C,float D)=>.5f*(2*B+(-A+C)*t+(2*A-5*B+4*C-D)*t*t+(-A+3*B-3*C+D)*t*t*t);result.Add(new PointF(F(a.X,b.X,c.X,d.X),F(a.Y,b.Y,c.Y,d.Y)));}}if(pts.Length>0)result.Add(pts[^1]);return result.ToArray();}
    static float Dist(PointF a,PointF b)=>MathF.Sqrt((a.X-b.X)*(a.X-b.X)+(a.Y-b.Y)*(a.Y-b.Y));
    (PointF point,float width)? Snap(PointF p)
    {
        float best=Math.Min(12/scale, 8f); (PointF point,float width)? hit=null;
        void Try(PointF q,float w){var d=Dist(p,q);if(d<=best){best=d;hit=(q,w);}}
        foreach(var (pts,w) in Roads()) for(int i=1;i<pts.Length;i++){var a=pts[i-1];var b=pts[i];float dx=b.X-a.X,dy=b.Y-a.Y,l=dx*dx+dy*dy;float t=l==0?0:Math.Clamp(((p.X-a.X)*dx+(p.Y-a.Y)*dy)/l,0,1);Try(new PointF(a.X+t*dx,a.Y+t*dy),w);}
        foreach(var a in anchors)Try(a.point,a.width);return hit;
    }
    void ReviewNetwork()
    {
        var roads=Roads().ToArray();
        var report=new List<string>();
        for(int i=0;i<roads.Length;i++)
        {
            var (pts,w)=roads[i];
            if(pts.Length<2 || !float.IsFinite(w) || w<=0 || w>100 || pts.Any(p=>!float.IsFinite(p.X)||!float.IsFinite(p.Y)||p.X<0||p.Y<0||p.X>=500||p.Y>=500))
            { report.Add($"Road {i}: invalid geometry or width"); continue; }
            foreach(var endpoint in new[]{pts[0],pts[^1]})
            {
                var hits=new List<float>();
                foreach(var a in anchors) if(Dist(endpoint,a.point)<=1f) hits.Add(a.width);
                if(Dist(pts[0],pts[^1])<=1f) hits.Add(w);
                for(int j=0;j<roads.Length;j++)
                {
                    if(i==j)continue;
                    var (other,ow)=roads[j];
                    for(int k=1;k<other.Length;k++)
                    {
                        var a=other[k-1];var b=other[k];float dx=b.X-a.X,dy=b.Y-a.Y,l=dx*dx+dy*dy;
                        float t=l==0?0:Math.Clamp(((endpoint.X-a.X)*dx+(endpoint.Y-a.Y)*dy)/l,0,1);
                        if(Dist(endpoint,new PointF(a.X+t*dx,a.Y+t*dy))<=1f){hits.Add(ow);break;}
                    }
                }
                if(hits.Count==0)report.Add($"Road {i} ({endpoint.X:F1}, {endpoint.Y:F1}): open endpoint");
                else if(hits.Any(v=>Math.Abs(v-w)>.1f))report.Add($"Road {i} ({endpoint.X:F1}, {endpoint.Y:F1}): width mismatch ({w:F1})");
            }
        }
        using var dialog=new Form{Text="Road connection review",Width=800,Height=500};
        dialog.Controls.Add(new TextBox{Dock=DockStyle.Fill,Multiline=true,ReadOnly=true,ScrollBars=ScrollBars.Both,Text=$"Roads: {roads.Length}; review candidates: {report.Count}\r\nEndpoint tolerance: 1 world unit. Open ends may be intentional.\r\n"+string.Join(Environment.NewLine,report)});
        dialog.ShowDialog(this);
    }
    void PaintMap(object? sender,PaintEventArgs e)
    {
        scale=Math.Max(.01f,Math.Min(canvas.Width/500f,canvas.Height/500f));offsetX=(canvas.Width-500*scale)/2;offsetY=(canvas.Height-500*scale)/2;
        var g=e.Graphics;g.SmoothingMode=SmoothingMode.AntiAlias;g.TranslateTransform(offsetX,offsetY);g.ScaleTransform(scale,scale);
        if(worldImage!=null)g.DrawImage(worldImage,new RectangleF(0,0,500,500));
        if(bakedImage!=null)g.DrawImage(bakedImage,bakedBounds);
        if(showRoads.Checked)foreach(var (pts,w) in Roads()) Draw(pts,w,Color.FromArgb(135,Color.BurlyWood));Draw(draft.ToArray(),(float)width.Value,Color.Gold);
        foreach(var c in conflicts){using var brush=new SolidBrush(c.state=="both_blocked"?Color.Red:c.state=="client_only"?Color.Orange:Color.MediumPurple);g.FillRectangle(brush,c.point.X-1,c.point.Y-1,2,2);}
        foreach(var a in anchors)g.FillEllipse(Brushes.Cyan,a.point.X-2,a.point.Y-2,4,4);
        void Draw(PointF[] pts,float w,Color c){using var pen=new Pen(c,w){StartCap=LineCap.Round,EndCap=LineCap.Round,LineJoin=LineJoin.Round};if(pts.Length>1)g.DrawLines(pen,pts);foreach(var p in pts)g.FillEllipse(Brushes.White,p.X-1,p.Y-1,2,2);}
    }
    void Commit(){if(busy)throw new InvalidOperationException("작업 중입니다.");if(draft.Count<2)throw new InvalidOperationException("두 점 이상 필요합니다.");lastOutput=null; bakedDesign=null; paths.Add(new JsonObject{["id"]="branch_"+Guid.NewGuid().ToString("N"),["width"]=(double)(snappedWidth??(float)width.Value),["smooth"]=false,["points"]=new JsonArray(draft.Select(p=>(JsonNode?)Node(p)).ToArray())});draft.Clear();bakedImage?.Dispose();bakedImage=null;conflicts.Clear();snappedWidth=null;width.Enabled=true;canvas.Invalidate();}
    string Save(){if(busy)throw new InvalidOperationException("작업 중입니다.");if(draft.Count>0)throw new InvalidOperationException("먼저 신규 길을 확정하세요.");var file=Path.Combine(dir,"RoadPaths.draft.json");File.WriteAllText(file,design.ToJsonString(new System.Text.Json.JsonSerializerOptions{WriteIndented=true}));status.Text=file;return file;}
    async System.Threading.Tasks.Task RunPython(params string[] args){var info=new ProcessStartInfo("py"){UseShellExecute=false,RedirectStandardOutput=true,RedirectStandardError=true,CreateNoWindow=true};info.ArgumentList.Add("-3");foreach(var a in args)info.ArgumentList.Add(a);using var p=Process.Start(info)??throw new InvalidOperationException("Python 실행 실패");var stdout=p.StandardOutput.ReadToEndAsync();var stderr=p.StandardError.ReadToEndAsync();await p.WaitForExitAsync();await stdout;var error=await stderr;if(p.ExitCode!=0)throw new InvalidOperationException(error);}
    void Preview(string folder){var land=JsonNode.Parse(File.ReadAllText(Path.Combine(folder,"Landscape.json")))!;float V(string k)=>(float)land[k]!.GetValue<double>();int ppu=(int)V("PixelsPerUnit");int w=(int)Math.Round(V("Width")*ppu),h=(int)Math.Round(V("Height")*ppu);using var full=new Bitmap(w,h);using(var g=Graphics.FromImage(full)){for(int y=0;y<h;y+=1024)for(int x=0;x<w;x+=1024){using var tile=LoadImage(Path.Combine(folder,$"{y/1024:000}_{x/1024:000}.png"));g.DrawImageUnscaled(tile,x,y);}}bakedImage?.Dispose();bakedImage=new Bitmap(full);bakedBounds=new RectangleF(V("X"),V("Y"),V("Width"),V("Height"));canvas.Invalidate();}
    async void Bake(){if(busy)return;try{var file=Save();busy=true;var output=Path.Combine(dir,"GeneratedRoads_"+Guid.NewGuid().ToString("N"));await RunPython(Path.Combine(dir,"Generate-Zone1RoadChunks.py"),"--design",file,"--landscape",landscapeFile,"--output",output);if(IsDisposed)return;Preview(output);conflicts.Clear();lastOutput=output;bakedDesign=design.ToJsonString();status.Text=output;canvas.Invalidate();}catch(Exception ex){if(!IsDisposed)MessageBox.Show(this,ex.Message);}finally{busy=false;}}
    async void Audit(){if(busy)return;try{using var d=new OpenFileDialog{Filter="서버 Block.json|*.json"};if(d.ShowDialog(this)!=DialogResult.OK)return;var file=Save();busy=true;var output=Path.Combine(dir,"Audit_"+Guid.NewGuid().ToString("N"));await RunPython(Path.Combine(dir,"Audit-Zone1RoadCollisions.py"),"--design",file,"--map",mapFile,"--block",d.FileName,"--landscape",landscapeFile,"--output",output);if(IsDisposed)return;Preview(Path.Combine(output,"Chunks"));conflicts.Clear();foreach(var c in JsonNode.Parse(File.ReadAllText(Path.Combine(output,"RoadAudit.json")))!["conflicts"]!.AsArray())conflicts.Add((Point(c!["world"]),c["state"]!.GetValue<string>()));status.Text=$"충돌 타일: {conflicts.Count} / {output}";canvas.Invalidate();}catch(Exception ex){if(!IsDisposed)MessageBox.Show(this,ex.Message);}finally{busy=false;}}

    async void Deploy(bool restore)
    {
        if(busy)return;
        try {
            string selected;
            if(restore){using var d=new FolderBrowserDialog{InitialDirectory=Path.Combine(dir,"RoadBackups")};if(d.ShowDialog(this)!=DialogResult.OK)return;selected=d.SelectedPath;}
            else {if(draft.Count>0 || lastOutput==null || bakedDesign!=design.ToJsonString())throw new InvalidOperationException("현재 경로를 먼저 확정하고 청크를 다시 생성하세요.");selected=lastOutput;}
            if(MessageBox.Show(this,"GameViewer 및 다른 GameTool 인스턴스를 종료했습니까? 현재 리소스는 백업됩니다.","돌길 적용",MessageBoxButtons.YesNo)!=DialogResult.Yes)return;
            busy=true;
            await RunPython(Path.Combine(dir,"Deploy-Zone1RoadChunks.py"),restore?"restore":"apply",selected,"--confirm");
            if(IsDisposed)return;
            lastOutput=null;bakedDesign=null;status.Text="리소스 교체 완료. 편집기를 닫고 다시 열어 주세요. 설계 JSON은 자동 교체되지 않습니다.";
            MessageBox.Show(this,status.Text);Close();
        } catch(Exception ex){if(!IsDisposed)MessageBox.Show(this,ex.Message);}finally{busy=false;}
    }
}
