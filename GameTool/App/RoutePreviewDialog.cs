using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Text.Json;
using System.Windows.Forms;
using System.Threading.Tasks;

namespace Game.Tool;
internal sealed class RoutePreviewDialog : Form
{
    readonly int w,h; readonly double tile; readonly string source; readonly bool[] blocked; readonly Bitmap image;
    readonly PictureBox view = new() { Dock=DockStyle.Fill, SizeMode=PictureBoxSizeMode.Zoom };
    readonly Label status = new() { Dock=DockStyle.Bottom, Height=48 };
    int start=-1, end=-1; int[] route=Array.Empty<int>(); bool busy;
    public RoutePreviewDialog(string root,string path)
    {
        using var doc=JsonDocument.Parse(File.ReadAllText(path)); var m=doc.RootElement;
        w=m.GetProperty("Width").GetInt32(); h=m.GetProperty("Height").GetInt32(); tile=m.GetProperty("TileSize").GetDouble();
        if(w<=0||h<=0||(long)w*h>2000000||!double.IsFinite(tile)||tile<=0) throw new InvalidDataException("Invalid map dimensions");
        var ids=Convert.FromBase64String(m.GetProperty("Tiles").GetString()!); var flags=Convert.FromBase64String(m.GetProperty("Blocked").GetString()!);
        if(ids.Length!=w*h*2||flags.Length!=w*h) throw new InvalidDataException("Invalid buffers");
        var defs=new Dictionary<int,bool>(); foreach(var d in m.GetProperty("TileDefs").EnumerateArray()) defs.Add(d.GetProperty("Id").GetInt32(),d.GetProperty("Blocked").GetBoolean());
        blocked=new bool[w*h]; for(int i=0;i<blocked.Length;i++) blocked[i]=flags[i]!=0||!defs.TryGetValue(ids[2*i]|ids[2*i+1]<<8,out bool b)||b;
        string blockPath=Path.Combine(root,"Block.json");
        source="tile flags only (Block.json missing)";
        double worldW=w*tile, worldH=h*tile;
        if(File.Exists(blockPath))
        {
            int pw=checked((int)Math.Ceiling(worldW)), ph=checked((int)Math.Ceiling(worldH));
            if((long)pw*ph>2000000) throw new InvalidDataException("Server grid exceeds 2,000,000 cells.");
            if(!Game.ZoneCore.BlockMapFile.Load(blockPath,m.GetProperty("ZoneId").GetUInt32(),0,0,(float)worldW,(float)worldH,Game.ZoneCore.BlockMap.DefaultCellSize,out var grid)||grid==null)
                throw new InvalidDataException("Server collision grid unavailable.");
            if(grid.CellsX!=pw||grid.CellsY!=ph) throw new InvalidDataException("Server grid dimensions differ.");
            var combined=new bool[pw*ph];
            for(int y=0;y<ph;y++) for(int x=0;x<pw;x++)
            {
                int tx=Math.Min(w-1,(int)((x+.5)/tile)), ty=Math.Min(h-1,(int)((y+.5)/tile));
                combined[y*pw+x]=blocked[ty*w+tx]||grid.IsCellBlocked(x,y);
            }
            w=pw; h=ph; tile=1; blocked=combined; source="server grid + tile flags";
        }
        image=new Bitmap(w,h,PixelFormat.Format32bppArgb); for(int i=0;i<blocked.Length;i++) image.SetPixel(i%w,i/w,blocked[i]?Color.FromArgb(130,62,62):Color.FromArgb(65,105,75));
        Text="A* Navigation Preview — grid approximation"; Width=1000; Height=800;
        var bar=new FlowLayoutPanel { Dock=DockStyle.Top,Height=42 }; var reset=new Button { Text="Reset",Width=100 }; bar.Controls.Add(reset);
        var review=new Button { Text="Server / BFS report",Width=180 }; bar.Controls.Add(review); review.Click+=(_,_)=>{using var d=new NavigationReviewDialog(root,path);d.ShowDialog(this);};
        Controls.Add(view);Controls.Add(status);Controls.Add(bar); StudioTheme.Apply(this);view.Image=image;
        status.Text="Click start, then destination. "+source+".";
        reset.Click+=(_,_)=>{if(busy)return;start=end=-1;route=Array.Empty<int>();view.Invalidate();status.Text="Select start and destination. "+source;};
        view.Paint+=(_,e)=>{var r=BoundsOfImage(); if(r.Width<=0)return; PointF P(int i)=>new(r.X+(i%w+.5f)*r.Width/w,r.Y+(i/w+.5f)*r.Height/h); using var pen=new Pen(Color.Cyan,2); if(route.Length>1){var points=Array.ConvertAll(route,P);e.Graphics.DrawLines(pen,points);} void Mark(int i,Brush brush){if(i<0)return;var p=P(i);e.Graphics.FillEllipse(brush,p.X-5,p.Y-5,10,10);}Mark(start,Brushes.Lime);Mark(end,Brushes.Gold);};
        view.MouseClick+=async (_,e)=>{if(busy)return;var r=BoundsOfImage();if(!r.Contains(e.Location))return;int x=(int)((e.X-r.X)*w/r.Width),y=(int)((e.Y-r.Y)*h/r.Height);if(x<0||x>=w||y<0||y>=h)return;int i=y*w+x;if(blocked[i]){status.Text="Blocked cell";return;}if(start<0||end>=0){start=i;end=-1;route=Array.Empty<int>();status.Text="Select destination";view.Invalidate();return;}end=i;busy=true;view.Invalidate();status.Text="Searching...";try{route=await Task.Run(()=>Find(blocked,w,h,start,end));if(!IsDisposed){status.Text=route.Length==0?"No grid route ("+source+")":$"{route.Length-1} steps / {(route.Length-1)*tile:F2} world units ({source})";view.Invalidate();}}catch(Exception ex){if(!IsDisposed)status.Text=ex.Message;}finally{busy=false;}};
    }
    RectangleF BoundsOfImage(){float s=Math.Min((float)view.Width/w,(float)view.Height/h);return new RectangleF((view.Width-w*s)/2,(view.Height-h*s)/2,w*s,h*s);}
    internal static int[] Find(bool[] blocked,int w,int h,int start,int end)
    {
        if(blocked[start]||blocked[end])return Array.Empty<int>();var cost=new int[blocked.Length];Array.Fill(cost,int.MaxValue);var parent=new int[blocked.Length];Array.Fill(parent,-1);
        var q=new PriorityQueue<(int cell,int g),int>();int H(int i)=>Math.Abs(i%w-end%w)+Math.Abs(i/w-end/w);cost[start]=0;q.Enqueue((start,0),H(start));
        while(q.TryDequeue(out var item,out _)){int a=item.cell;if(item.g!=cost[a])continue;if(a==end){var path=new List<int>();for(int p=end;p!=-1;p=parent[p])path.Add(p);path.Reverse();return path.ToArray();}void Visit(int b){int g=item.g+1;if(blocked[b]||g>=cost[b])return;cost[b]=g;parent[b]=a;q.Enqueue((b,g),g+H(b));}if(a%w>0)Visit(a-1);if(a%w+1<w)Visit(a+1);if(a/w>0)Visit(a-w);if(a/w+1<h)Visit(a+w);}
        return Array.Empty<int>();
    }
    protected override void Dispose(bool disposing){if(disposing){view.Image=null;image?.Dispose();}base.Dispose(disposing);}
}
