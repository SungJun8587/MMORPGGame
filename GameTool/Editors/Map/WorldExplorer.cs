using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows.Forms;
using Game.MapCore;

namespace Game.MapEditor;

internal sealed class WorldExplorer : Form
{
    readonly MapFile map;
    readonly string mapPath;
    readonly string exportDataDir;
    readonly Bitmap ground;
    readonly AtlasFile? atlas;
    readonly List<Bitmap> pages = new();
    readonly List<(Bitmap Image, RectangleF Bounds)> landscape = new();
    int landscapeCount;
    Bitmap? miniImage;
    int miniMask = -1;
    int VisualMask() => LayerMask() & 7;
    readonly List<BlockOut> blocks;
    readonly List<CollisionReview.Shape>? actualBlocks;
    readonly string collisionSource;
    readonly string serverBlockPath;
    Bitmap? serverGrid;
    string serverGridStatus = "not inspected";
    bool serverGridAttempted;
    readonly List<SpawnArea> spawns = new();
    readonly List<(string Name,float X,float Y)> npcs = new();
    readonly Panel viewport = new BufferedPanel { Dock = DockStyle.Fill, BackColor = Color.FromArgb(24,29,34) };
    readonly PropertyGrid inspector = new() { Dock = DockStyle.Fill, HelpVisible = false, ToolbarVisible = false };
    readonly ToolStripStatusLabel status = new();
    readonly CheckedListBox layers = new() { Dock = DockStyle.Top, Height = 180, CheckOnClick = true };
    float zoom = 1, cx, cy;
    readonly ToolStripStatusLabel cursorStatus = new();
    readonly NumericUpDown jumpX = new() { DecimalPlaces = 1, Width = 75 };
    readonly NumericUpDown jumpY = new() { DecimalPlaces = 1, Width = 75 };
    readonly ComboBox exportSize = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 80 };
    readonly Panel minimap = new BufferedPanel { Dock = DockStyle.Bottom, Height = 180, BackColor = Color.FromArgb(232,238,245) };
    RectangleF MiniBounds() {
        float scale=Math.Max(.00001f,Math.Min((minimap.Width-16f)/map.WorldWidth,(minimap.Height-16f)/map.WorldHeight));
        float w=map.WorldWidth*scale,h=map.WorldHeight*scale;
        return new RectangleF((minimap.Width-w)/2,(minimap.Height-h)/2,w,h);
    }
    void DrawMini(Graphics g) {
        var r=MiniBounds(); g.InterpolationMode=InterpolationMode.NearestNeighbor; int mask=VisualMask();
        if(miniImage==null || miniMask!=mask){
            var next=RenderBitmap(512,mask);
            miniImage?.Dispose(); miniImage=next; miniMask=mask;
        }
        g.DrawImage(miniImage,r);
        float sx=r.Width/map.WorldWidth,sy=r.Height/map.WorldHeight;
        var view=new RectangleF(r.X+(cx-viewport.Width/(2*zoom))*sx,r.Y+(cy-viewport.Height/(2*zoom))*sy,viewport.Width/zoom*sx,viewport.Height/zoom*sy);
        var state=g.Save();g.SetClip(r);using var pen=new Pen(Color.Cyan,2);g.DrawRectangle(pen,view.X,view.Y,view.Width,view.Height);g.Restore(state);
    }
    void NavigateMini(Point p) { var r=MiniBounds();cx=(p.X-r.X)/r.Width*map.WorldWidth;cy=(p.Y-r.Y)/r.Height*map.WorldHeight;RefreshView(); }
    Point last, down;
    bool dragging;
    public bool EditRequested { get; private set; }
    sealed class BufferedPanel : Panel { public BufferedPanel() { DoubleBuffered = true; ResizeRedraw = true; } }
    public WorldExplorer(MapFile map, string path, string? dataDir)
    {
        this.map = map; mapPath = Path.GetFullPath(path); exportDataDir = Path.GetFullPath(dataDir ?? Path.GetDirectoryName(Path.GetDirectoryName(mapPath)!)!); Text = $"World Editor | Zone {map.ZoneId} | {map.WorldWidth} × {map.WorldHeight}";
        Width = 1440; Height = 900; MinimumSize = new Size(900,600); StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.FromArgb(232,238,245); ForeColor = Color.FromArgb(38,52,69);
        ground = new Bitmap(map.Width,map.Height);
        for(int y=0;y<map.Height;y++) for(int x=0;x<map.Width;x++) ground.SetPixel(x,y,Color.FromArgb(unchecked((int)0xff000000) | (map.FindTileDef(map.TileAt(x,y))?.Color ?? 0x526b40)));
        string mapDir = Path.GetDirectoryName(Path.GetFullPath(path))!;
        string dir = File.Exists(Path.Combine(mapDir,"Atlas.json")) ? mapDir : Game.MapCore.MapAssetPaths.Resolve(dataDir ?? Path.GetDirectoryName(mapDir)!);
        atlas = AtlasFile.Load(Path.Combine(dir,"Atlas.json"),out _);
        if(atlas != null) try { foreach(string file in new[]{atlas.Image}.Concat(atlas.AdditionalImages)) pages.Add(ReadBitmap(Path.Combine(dir,file))); if(atlas.ValidatePages(pages.Select(p=>(p.Width,p.Height)).ToList()) != null) throw new InvalidDataException("Atlas bounds"); } catch { foreach(var p in pages)p.Dispose(); pages.Clear(); }
        if(LandscapeLayout.Supports(map)) try {
            string root=Path.Combine(dir,"Zone1","Ground");
            foreach(var layer in LandscapeCatalog.Load(root).Layers) {
                string folder=LandscapeCatalog.DirectoryFor(root,layer); var region=LandscapeRegion.Load(folder); landscapeCount+=region.Count;
                for(int k=0;k<region.Count;k++) {
                    string file=region.ChunkPath(folder,k); if(!File.Exists(file))continue;
                    var b=ReadBitmap(file); if(!region.ValidSize(k,b.Width,b.Height)){b.Dispose();continue;}
                    landscape.Add((b,region.Bounds(k)));
                }
            }
        } catch(Exception ex) { Console.Error.WriteLine(ex.Message); }
        blocks=BlockExport.BuildBlocks(map);
        string blockPath=Path.Combine(dataDir??Path.GetDirectoryName(mapDir)!,"Block.json");
        serverBlockPath=blockPath;
        try { actualBlocks=CollisionReview.Load(blockPath,map.ZoneId); collisionSource="Block.json"; }
        catch(Exception ex) { collisionSource="Generated preview only: "+ex.Message; }
        string npcPath=Path.Combine(dataDir??Path.GetDirectoryName(mapDir)!,"Npc.json");
        if(File.Exists(npcPath)) using(var doc=JsonDocument.Parse(File.ReadAllText(npcPath))) foreach(var n in doc.RootElement.GetProperty("Npc").EnumerateArray()) if(n.GetProperty("ZoneId").GetUInt32()==map.ZoneId) npcs.Add((n.GetProperty("Name").GetString()??"NPC",n.GetProperty("X").GetSingle(),n.GetProperty("Y").GetSingle()));
        string spawnPath=Path.Combine(dataDir??Path.GetDirectoryName(mapDir)!,"Spawn.json");
        if(File.Exists(spawnPath)) using(var doc=JsonDocument.Parse(File.ReadAllText(spawnPath))) foreach(var n in doc.RootElement.GetProperty("Spawn").EnumerateArray()) if(n.GetProperty("ZoneId").GetUInt32()==map.ZoneId) spawns.Add(new SpawnArea { MonsterId=n.GetProperty("MonsterId").GetUInt32(), Count=n.GetProperty("Count").GetUInt32(), X=n.GetProperty("X").GetSingle(), Y=n.GetProperty("Y").GetSingle(), Radius=n.GetProperty("Radius").GetSingle() });
        if(!File.Exists(spawnPath)) spawns.AddRange(map.Spawns);
        var tools=new ToolStrip { GripStyle=ToolStripGripStyle.Hidden, Dock=DockStyle.Top, BackColor=Color.FromArgb(246,249,252), ForeColor=Color.FromArgb(38,52,69), Padding=new Padding(8,5,8,5), Renderer=new ToolStripProfessionalRenderer(new EditorColors()) };
        void Button(string name,Action action){var b=new ToolStripButton(name);b.Click+=(s,e)=>action();b.ForeColor=Color.FromArgb(38,52,69); b.Padding=new Padding(5,2,5,2); tools.Items.Add(b);}
        Button("전체 보기",Fit); Button("시작 광장",()=>Jump(240,250)); Button("확대",()=>Zoom(1.25f,viewport.Width/2,viewport.Height/2)); Button("축소",()=>Zoom(.8f,viewport.Width/2,viewport.Height/2)); var exportMenu=new ToolStripDropDownButton("내보내기") { ForeColor=Color.FromArgb(38,52,69) };
        exportMenu.DropDownItems.Add("PNG 이미지 저장",null,(s,e)=>Export()); exportMenu.DropDownItems.Add("BAT 저장",null,(s,e)=>SaveBatch()); exportMenu.DropDownItems.Add("여러 Zone BAT 저장",null,(s,e)=>SaveBatchMany()); tools.Items.Add(exportMenu); Button("OpenTK 편집기",()=>{EditRequested=true;Close();});
        Button("3D 미리보기", Preview3D); Button("현재 위치 3D",()=>Preview3DAt(true));
        jumpX.Maximum=(decimal)map.WorldWidth; jumpY.Maximum=(decimal)map.WorldHeight;
        tools.Items.Add(new ToolStripSeparator()); tools.Items.Add(new ToolStripLabel("X") { ForeColor=Color.FromArgb(38,52,69) }); tools.Items.Add(new ToolStripControlHost(jumpX)); tools.Items.Add(new ToolStripLabel("Y") { ForeColor=Color.FromArgb(38,52,69) }); tools.Items.Add(new ToolStripControlHost(jumpY)); Button("좌표 이동",()=>Jump((float)jumpX.Value,(float)jumpY.Value));
        exportSize.Items.AddRange(new object[]{"2048","4096","8192"}); exportSize.SelectedIndex=1; tools.Items.Add(new ToolStripControlHost(exportSize));
        var left=new Panel{Dock=DockStyle.Left,Width=190,BackColor=Color.FromArgb(246,249,252)}; var right=new Panel{Dock=DockStyle.Right,Width=260,BackColor=Color.FromArgb(246,249,252)};
        var places=new ListBox{Dock=DockStyle.Fill}; left.Controls.Add(places);
        var points=map.Regions.Select(r=>(r.Name,r.X,r.Y)).Concat(npcs).ToList();
        var filtered=points.ToList();
        var search=new TextBox{Dock=DockStyle.Top,PlaceholderText="지역 / NPC 검색"};
        void FilterPlaces(){filtered=points.Where(p=>p.Name.Contains(search.Text.Trim(),StringComparison.OrdinalIgnoreCase)).ToList();places.Items.Clear();foreach(var p in filtered)places.Items.Add(p.Name);}
        search.TextChanged+=(s,e)=>FilterPlaces(); FilterPlaces();
        places.SelectedIndexChanged+=(s,e)=>{if(places.SelectedIndex>=0){var p=filtered[places.SelectedIndex];Jump(p.X,p.Y);}};
        left.Controls.Add(search);left.Controls.Add(minimap);
        minimap.Paint+=(s,e)=>DrawMini(e.Graphics);minimap.MouseDown+=(s,e)=>{if(e.Button==MouseButtons.Left)NavigateMini(e.Location);};
        minimap.MouseMove+=(s,e)=>{if(e.Button==MouseButtons.Left)NavigateMini(e.Location);};
        var presets=new ComboBox{Dock=DockStyle.Top,DropDownStyle=ComboBoxStyle.DropDownList};
        presets.Items.AddRange(new object[]{"레이어 프리셋","경관 / 오브젝트","NPC / 스폰","충돌 검토","전체 표시"});presets.SelectedIndex=0;
        presets.SelectedIndexChanged+=(s,e)=>{int mask=presets.SelectedIndex switch{1=>7,2=>63,3=>455,4=>511,_=>-1};if(mask>=0)for(int i=0;i<layers.Items.Count;i++)layers.SetItemChecked(i,(mask&(1<<i))!=0);};
        left.Controls.Add(presets);
        places.BackColor=Color.White; places.ForeColor=Color.FromArgb(38,52,69); places.BorderStyle=BorderStyle.None; layers.BackColor=Color.FromArgb(246,249,252); layers.ForeColor=Color.FromArgb(38,52,69); layers.BorderStyle=BorderStyle.None;
        left.Controls.Add(layers); foreach(string name in new[]{"논리 지면","비타일 경관","오브젝트","NPC","스폰 영역","지역","충돌","격자","서버 충돌 격자"})layers.Items.Add(name,layers.Items.Count<6);
        layers.ItemCheck+=(s,e)=>{if(IsHandleCreated) BeginInvoke(new Action(()=>{if(!IsDisposed){if(On(8)) EnsureServerGrid(); RefreshView();}}));}; inspector.ViewBackColor=Color.White; inspector.ViewForeColor=Color.FromArgb(38,52,69); inspector.CategoryForeColor=Color.FromArgb(55,111,168); inspector.LineColor=Color.FromArgb(202,213,226); right.Controls.Add(inspector); inspector.SelectedObject=new { map.ZoneId,map.WorldWidth,map.WorldHeight,Objects=map.Objects.Count,Collision=actualBlocks?.Count??blocks.Count,CollisionSource=collisionSource,LandscapeChunks=landscape.Count };
        var strip=new StatusStrip { BackColor=Color.FromArgb(246,249,252), ForeColor=Color.FromArgb(38,52,69) };strip.Items.Add(status); strip.Items.Add(cursorStatus); Controls.Add(viewport);Controls.Add(left);Controls.Add(right);Controls.Add(tools);Controls.Add(strip);
        viewport.Paint+=(s,e)=>Draw(e.Graphics,viewport.Width,viewport.Height);
        viewport.MouseDown+=(s,e)=>{if(e.Button==MouseButtons.Left||e.Button==MouseButtons.Right){last=down=e.Location;dragging=true;viewport.Capture=true;}};
        viewport.MouseMove+=(s,e)=>{cursorStatus.Text=$" | 포인터 {cx+(e.X-viewport.Width/2f)/zoom:F1}, {cy+(e.Y-viewport.Height/2f)/zoom:F1}";if(dragging){cx-=(e.X-last.X)/zoom;cy-=(e.Y-last.Y)/zoom;last=e.Location;RefreshView();}};
        viewport.MouseUp+=(s,e)=>{if(dragging&&e.Button==MouseButtons.Left&&Math.Abs(e.X-down.X)+Math.Abs(e.Y-down.Y)<5)Inspect(e.X,e.Y);dragging=false;viewport.Capture=false;};
        viewport.MouseCaptureChanged+=(s,e)=>{if(!viewport.Capture)dragging=false;}; viewport.MouseWheel+=(s,e)=>Zoom((float)Math.Pow(1.2,e.Delta/120.0),e.X,e.Y);
        KeyPreview=true; KeyDown+=(s,e)=>{if(search.Focused || ActiveControl is NumericUpDown || ActiveControl is ComboBox)return; if(e.KeyCode==Keys.Home){Fit();e.Handled=true;} else if(e.KeyCode==Keys.F){Jump(240,250);e.Handled=true;}};
        Shown+=(s,e)=>Fit();
    }
    sealed class EditorColors : ProfessionalColorTable
    {
        public override Color ToolStripGradientBegin => Color.FromArgb(246,249,252);
        public override Color ToolStripGradientMiddle => ToolStripGradientBegin;
        public override Color ToolStripGradientEnd => ToolStripGradientBegin;
        public override Color ButtonSelectedHighlight => Color.FromArgb(211,229,248);
        public override Color ButtonSelectedGradientBegin => ButtonSelectedHighlight;
        public override Color ButtonSelectedGradientEnd => ButtonSelectedHighlight;
        public override Color ButtonSelectedBorder => Color.FromArgb(55,111,168);
    }
    static Bitmap ReadBitmap(string path){using var b=new Bitmap(path);return new Bitmap(b);}
    bool On(int i)=>layers.GetItemChecked(i);
    void Fit(){zoom=Math.Max(.01f,Math.Min((viewport.Width-20)/map.WorldWidth,(viewport.Height-20)/map.WorldHeight));cx=map.WorldWidth/2;cy=map.WorldHeight/2;RefreshView();}
    void Jump(float x,float y){cx=x;cy=y;zoom=8;RefreshView();}
    void Zoom(float factor,int x,int y){float old=zoom;zoom=Math.Clamp(zoom*factor,.05f,40);cx+=(x-viewport.Width/2f)*(1/old-1/zoom);cy+=(y-viewport.Height/2f)*(1/old-1/zoom);RefreshView();}
    void RefreshView(){cx=Math.Clamp(cx,0,map.WorldWidth);cy=Math.Clamp(cy,0,map.WorldHeight);status.Text=$"Zone {map.ZoneId} | X {cx:F1} Y {cy:F1} | {zoom:F2} px/unit | 경관 {landscape.Count}/{landscapeCount} | Atlas {pages.Count} pages | {collisionSource} | Server grid: {serverGridStatus}";viewport.Invalidate();minimap.Invalidate();}
    void EnsureServerGrid()
    {
        if(serverGridAttempted) return;
        serverGridAttempted=true;
        Bitmap? pending=null;
        try
        {
            if(!File.Exists(serverBlockPath)) throw new FileNotFoundException("Block.json missing");
            float cell=Game.ZoneCore.BlockMap.DefaultCellSize;
            double cols=Math.Ceiling(map.WorldWidth/(double)cell), rows=Math.Ceiling(map.WorldHeight/(double)cell);
            if(!double.IsFinite(cols)||!double.IsFinite(rows)||cols<1||rows<1||cols*rows>2000000)
                throw new InvalidDataException("Grid exceeds review limit");
            if(!Game.ZoneCore.BlockMapFile.Load(serverBlockPath,checked((uint)map.ZoneId),0,0,map.WorldWidth,map.WorldHeight,cell,out var grid)||grid==null)
                throw new InvalidDataException("Server collision load failed");
            if(grid.CellsX!=(int)cols||grid.CellsY!=(int)rows) throw new InvalidDataException("Grid dimensions differ");
            pending=new Bitmap(grid.CellsX,grid.CellsY,System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            int count=0;
            for(int y=0;y<grid.CellsY;y++) for(int x=0;x<grid.CellsX;x++)
                if(grid.IsCellBlocked(x,y)){pending.SetPixel(x,y,Color.FromArgb(125,255,50,180));count++;}
            serverGrid=pending; pending=null;
            serverGridStatus=$"{count} blocked / {grid.CellsX} x {grid.CellsY}; cell {cell}";
        }
        catch(Exception ex){serverGridStatus="unverified: "+ex.Message;}
        finally{pending?.Dispose();}
    }
    void Draw(Graphics g,int w,int h,int? layerMask=null){
        bool Visible(int i)=>layerMask.HasValue?(layerMask.Value & (1<<i))!=0:On(i);g.Clear(viewport.BackColor);g.TranslateTransform(w/2f,h/2f);g.ScaleTransform(zoom,zoom);g.TranslateTransform(-cx,-cy);g.InterpolationMode=InterpolationMode.NearestNeighbor;
        if(Visible(0))g.DrawImage(ground,new RectangleF(0,0,map.WorldWidth,map.WorldHeight));g.InterpolationMode=InterpolationMode.HighQualityBilinear;
        var visible=new RectangleF(cx-w/(2*zoom),cy-h/(2*zoom),w/zoom,h/zoom);
        if(Visible(1))foreach(var p in landscape)if(p.Bounds.IntersectsWith(visible))g.DrawImage(p.Image,p.Bounds);
        if(Visible(2))foreach(var o in map.Objects.OrderBy(o=>o.Y)){if(!map.Templates.TryGetValue(o.Template,out var t))continue;ObjectVisual.Size(map,t,o,true,out float ow,out float oh);var state=g.Save();g.TranslateTransform(o.X,o.Y);g.RotateTransform(o.Rotation);if(o.Flip){g.TranslateTransform((1-2*t.PivotX)*ow,0);g.ScaleTransform(-1,1);}var rect=new RectangleF(-ow*t.PivotX,-oh*t.PivotY,ow,oh);if(atlas!=null&&atlas.Sprites.TryGetValue(t.Sprite,out var a)&&a.Page>=0&&a.Page<pages.Count)g.DrawImage(pages[a.Page],rect,new RectangleF(a.X,a.Y,a.W,a.H),GraphicsUnit.Pixel);else g.FillRectangle(Brushes.DarkOliveGreen,rect);g.Restore(state);}
        using var pen=new Pen(Color.FromArgb(180,255,95,70),1/zoom);using var fill=new SolidBrush(Color.FromArgb(75,255,60,40));
        if(Visible(6)&&actualBlocks!=null)foreach(var b in actualBlocks){
            var r=b.Circle?new RectangleF((float)(b.X-b.R),(float)(b.Y-b.R),(float)(2*b.R),(float)(2*b.R)):new RectangleF((float)b.X,(float)b.Y,(float)b.W,(float)b.H);
            if(b.Circle){g.FillEllipse(fill,r);g.DrawEllipse(pen,r);}else{g.FillRectangle(fill,r);g.DrawRectangle(pen,r.X,r.Y,r.Width,r.Height);}
        }
        if(Visible(6)&&actualBlocks==null)foreach(var b in blocks){var r=b.Type==Collider.Circle?new RectangleF((float)(b.X-b.R),(float)(b.Y-b.R),(float)(2*b.R),(float)(2*b.R)):new RectangleF((float)b.X,(float)b.Y,(float)b.W,(float)b.H);if(b.Type==Collider.Circle){g.FillEllipse(fill,r);g.DrawEllipse(pen,r);}else{g.FillRectangle(fill,r);g.DrawRectangle(pen,r.X,r.Y,r.Width,r.Height);}}
        if(Visible(8)&&serverGrid!=null){
            var previous=g.InterpolationMode;
            g.InterpolationMode=InterpolationMode.NearestNeighbor;
            var state=g.Save();
            g.SetClip(new RectangleF(0,0,map.WorldWidth,map.WorldHeight),CombineMode.Intersect);
            float cell=Game.ZoneCore.BlockMap.DefaultCellSize;
            g.DrawImage(serverGrid,new RectangleF(0,0,serverGrid.Width*cell,serverGrid.Height*cell));
            g.Restore(state);g.InterpolationMode=previous;
        }
        if(Visible(7)){using var grid=new Pen(Color.FromArgb(65,255,255,255),1/zoom);float step=map.TileSize;while(step*zoom<12)step*=2;for(float x=0;x<=map.WorldWidth;x+=step)g.DrawLine(grid,x,0,x,map.WorldHeight);for(float y=0;y<=map.WorldHeight;y+=step)g.DrawLine(grid,0,y,map.WorldWidth,y);}
        using var font=new Font("Segoe UI",12/zoom,GraphicsUnit.Pixel);void Mark(string name,float x,float y,Brush brush){g.FillEllipse(brush,x-3/zoom,y-3/zoom,6/zoom,6/zoom);g.DrawString(name,font,Brushes.Black,x+5/zoom,y+1/zoom);g.DrawString(name,font,brush,x+4/zoom,y);}
        if(Visible(3))foreach(var n in npcs)Mark(n.Name,n.X,n.Y,Brushes.LightSkyBlue);
        if(Visible(4))foreach(var s in spawns){g.DrawEllipse(pen,s.X-s.Radius,s.Y-s.Radius,s.Radius*2,s.Radius*2);Mark($"Monster {s.MonsterId} ×{s.Count}",s.X,s.Y,Brushes.Gold);}
        if(Visible(5))foreach(var r in map.Regions)Mark(r.Name,r.X,r.Y,Brushes.White);
    }
    void Inspect(int sx,int sy){float x=cx+(sx-viewport.Width/2f)/zoom,y=cy+(sy-viewport.Height/2f)/zoom;var hit=map.Objects.Where(o=>ObjectVisual.Bounds(map,o,true,out float x0,out float y0,out float x1,out float y1)&&x>=x0&&x<=x1&&y>=y0&&y<=y1).OrderByDescending(o=>o.Y).FirstOrDefault();inspector.SelectedObject=hit==null?new {X=x,Y=y}:new {hit.Template,hit.X,hit.Y,hit.Scale,hit.Rotation,hit.Flip};}
    void Preview3D()=>Preview3DAt(false);
    void Preview3DAt(bool current)
    {
        try {
            using var image=RenderBitmap(2048,VisualMask());
            using var preview=new WorldPreview3D(image,map.WorldWidth,map.WorldHeight,
                current?cx-map.WorldWidth/2:0,current?cy-map.WorldHeight/2:0,current);
            preview.Run();
        }
        catch(Exception ex){MessageBox.Show(this,ex.Message);}
    }
    Bitmap RenderBitmap(int size,int mask)
    {
        float z=zoom,x=cx,y=cy;
        try {
            if((mask&256)!=0) EnsureServerGrid();
            zoom=size/Math.Max(map.WorldWidth,map.WorldHeight);
            cx=map.WorldWidth/2;cy=map.WorldHeight/2;
            var bitmap=new Bitmap(Math.Max(1,(int)Math.Ceiling(map.WorldWidth*zoom)),Math.Max(1,(int)Math.Ceiling(map.WorldHeight*zoom)),System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            try { using var g=Graphics.FromImage(bitmap); Draw(g,bitmap.Width,bitmap.Height,mask); return bitmap; }
            catch { bitmap.Dispose(); throw; }
        }
        finally { zoom=z;cx=x;cy=y; }
    }
    internal void ExportPng(string output, int size, int mask)
    {
        if(size!=2048 && size!=4096 && size!=8192) throw new ArgumentOutOfRangeException(nameof(size));
        if(mask<0 || mask>511) throw new ArgumentOutOfRangeException(nameof(mask));
        WorldMapBatch.Validate(map);
        using var bitmap=RenderBitmap(size,mask);
        output=Path.GetFullPath(output);
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        string temp=output+"."+Guid.NewGuid().ToString("N")+".tmp";
        try { bitmap.Save(temp,System.Drawing.Imaging.ImageFormat.Png); File.Move(temp,output,true); }
        finally { if(File.Exists(temp)) File.Delete(temp); }
    }
    int LayerMask(){int mask=0;for(int i=0;i<layers.Items.Count;i++)if(On(i))mask|=1<<i;return mask;}
    int ExportResolution()=>int.Parse((string)exportSize.SelectedItem!);
    void Export()
    {
        using var d=new SaveFileDialog{Filter="PNG|*.png",FileName=$"zone{map.ZoneId}.png"};
        if(d.ShowDialog(this)!=DialogResult.OK)return;
        try{ExportPng(d.FileName,ExportResolution(),LayerMask());}catch(Exception ex){MessageBox.Show(this,ex.Message);}
    }
    void SaveBatch()
    {
        using var d=new SaveFileDialog{Filter="Batch|*.bat",FileName=$"Export_Zone{map.ZoneId}.bat",DefaultExt="bat",AddExtension=true};
        if(d.ShowDialog(this)!=DialogResult.OK)return;
        try
        {
            string exe=WorldMapBatch.ReleaseExecutable();
            WorldMapBatch.Validate(map);
            WorldMapBatch.Write(d.FileName,exe,mapPath,exportDataDir,ExportResolution(),LayerMask(),$"zone{map.ZoneId}.png");
            MessageBox.Show(this,"BAT 저장 완료. 실행하면 BAT 폴더에 PNG가 저장됩니다.");
        }
        catch(Exception ex){MessageBox.Show(this,ex.Message);}
    }
    void SaveBatchMany()
    {
        using var pick = new OpenFileDialog { Filter="Map JSON|*.map.json;*.json", Multiselect=true, InitialDirectory=Path.GetDirectoryName(mapPath) };
        if(pick.ShowDialog(this)!=DialogResult.OK)return;
        try
        {
            string exe=WorldMapBatch.ReleaseExecutable();
            var jobs=new List<(string Map,string Output)>();
            foreach(string file in pick.FileNames)
            {
                var candidate=MapIo.Load(file,out string error);
                if(candidate==null)throw new InvalidDataException(file+": "+error);
                WorldMapBatch.Validate(candidate);
                jobs.Add((file,$"zone{candidate.ZoneId}.png"));
            }
            using var save=new SaveFileDialog { Filter="Batch|*.bat",FileName="Export_WorldMaps.bat",DefaultExt="bat",AddExtension=true };
            if(save.ShowDialog(this)!=DialogResult.OK)return;
            WorldMapBatch.WriteMany(save.FileName,exe,jobs,exportDataDir,ExportResolution(),LayerMask());
            MessageBox.Show(this,$"{jobs.Count}개 Zone BAT 저장 완료. PNG 및 실행 로그는 BAT 폴더에 저장됩니다.");
        }
        catch(Exception ex){MessageBox.Show(this,ex.Message);}
    }
    protected override void Dispose(bool disposing){if(disposing){miniImage?.Dispose();serverGrid?.Dispose();ground.Dispose();foreach(var p in pages)p.Dispose();foreach(var p in landscape)p.Image.Dispose();}base.Dispose(disposing);}
}
