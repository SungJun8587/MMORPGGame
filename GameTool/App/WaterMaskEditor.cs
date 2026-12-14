using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Windows.Forms;
using System.Collections.Generic;
namespace Game.Tool;
internal sealed class WaterMaskEditor : Form
{
    Bitmap? mask;
    readonly Panel canvas=new(){Dock=DockStyle.Fill,BackColor=Color.DarkSlateGray};
    readonly Label status=new(){Dock=DockStyle.Bottom,Height=32};
    readonly CheckBox erase=new(){Text="Clear water bit",AutoSize=true};
    readonly NumericUpDown radius=new(){Minimum=0,Maximum=20,Value=0};
    readonly Stack<Dictionary<Point,int>> undo=new();
    Rectangle view;
    public WaterMaskEditor()
    {
        Text="Offline R8 water mask editor";Width=1000;Height=800;
        var bar=new FlowLayoutPanel{Dock=DockStyle.Top,Height=44};
        void Add(string text,Action action){var b=new Button{Text=text,AutoSize=true};b.Click+=(_,_)=>{try{action();}catch(Exception ex){MessageBox.Show(this,ex.Message);}};bar.Controls.Add(b);}
        Add("Open mask",Open);Add("Save new PNG",Save);Add("Undo",Undo);Add("Connectivity",Review);
        bar.Controls.Add(erase);bar.Controls.Add(new Label{Text="Radius (cells)",AutoSize=true});bar.Controls.Add(radius);
        Controls.Add(canvas);Controls.Add(bar);Controls.Add(status);
        canvas.Paint+=(_,e)=>{if(mask==null)return;float s=Math.Min(canvas.Width/(float)mask.Width,canvas.Height/(float)mask.Height);view=new Rectangle(0,0,Math.Max(1,(int)(mask.Width*s)),Math.Max(1,(int)(mask.Height*s)));e.Graphics.InterpolationMode=System.Drawing.Drawing2D.InterpolationMode.NearestNeighbor;e.Graphics.PixelOffsetMode=System.Drawing.Drawing2D.PixelOffsetMode.Half;using var attrs=new ImageAttributes();var colors=new ColorMap[32];for(int i=0;i<32;i++)colors[i]=new ColorMap{OldColor=Color.FromArgb(i,i,i),NewColor=(i&16)!=0?Color.DeepSkyBlue:Color.FromArgb(65,65,65)};attrs.SetRemapTable(colors);e.Graphics.DrawImage(mask,view,0,0,mask.Width,mask.Height,GraphicsUnit.Pixel,attrs);};
        canvas.Resize+=(_,_)=>canvas.Invalidate();canvas.MouseClick+=(_,e)=>{if(e.Button==MouseButtons.Left)PaintCell(e.Location);};
        status.Text="Open raw grayscale R8 PNG. Only bit 16 is edited; other flags are preserved.";
    }
    void Open(){using var d=new OpenFileDialog{Filter="PNG|*.png"};if(d.ShowDialog(this)!=DialogResult.OK)return;using var src=new Bitmap(d.FileName);if((long)src.Width*src.Height>2000000)throw new InvalidDataException("Mask too large.");var next=new Bitmap(src.Width,src.Height,PixelFormat.Format32bppArgb);try{for(int y=0;y<src.Height;y++)for(int x=0;x<src.Width;x++){var c=src.GetPixel(x,y);if(c.A!=255||c.R!=c.G||c.R!=c.B||c.R>31)throw new InvalidDataException("Invalid raw R8 flags.");next.SetPixel(x,y,c);}}catch{next.Dispose();throw;}mask?.Dispose();mask=next;undo.Clear();canvas.Invalidate();}
    void PaintCell(Point p){if(mask==null||!view.Contains(p))return;int x=(int)((long)p.X*mask.Width/view.Width),y=(int)((long)p.Y*mask.Height/view.Height),r=(int)radius.Value;var changes=new Dictionary<Point,int>();for(int j=Math.Max(0,y-r);j<=Math.Min(mask.Height-1,y+r);j++)for(int i=Math.Max(0,x-r);i<=Math.Min(mask.Width-1,x+r);i++){if((i-x)*(i-x)+(j-y)*(j-y)>r*r)continue;int old=mask.GetPixel(i,j).R,v=erase.Checked?old&~16:old|16;if(v==old)continue;changes.Add(new Point(i,j),old);mask.SetPixel(i,j,Color.FromArgb(v,v,v));}if(changes.Count>0){if(undo.Count>=100)undo.Clear();undo.Push(changes);}status.Text=$"Cell {x}, {y}: {changes.Count} changed";canvas.Invalidate();}
    void Undo(){if(mask==null||undo.Count==0)return;foreach(var kv in undo.Pop()){int v=kv.Value;mask.SetPixel(kv.Key.X,kv.Key.Y,Color.FromArgb(v,v,v));}canvas.Invalidate();}
    void Save(){if(mask==null)return;using var d=new SaveFileDialog{Filter="PNG|*.png",FileName="water.edited.png"};if(d.ShowDialog(this)!=DialogResult.OK)return;using var stream=new FileStream(d.FileName,FileMode.CreateNew);mask.Save(stream,ImageFormat.Png);status.Text="Saved offline mask: "+d.FileName;}
    void Review(){if(mask==null)return;int w=mask.Width,h=mask.Height;var wet=new bool[w*h];for(int y=0;y<h;y++)for(int x=0;x<w;x++)wet[y*w+x]=(mask.GetPixel(x,y).R&16)!=0;int components=0,largest=0,total=0;var q=new Queue<int>();for(int i=0;i<wet.Length;i++){if(!wet[i])continue;components++;int size=0;wet[i]=false;q.Enqueue(i);while(q.Count>0){int p=q.Dequeue();size++;void Visit(int n){if(!wet[n])return;wet[n]=false;q.Enqueue(n);}if(p%w>0)Visit(p-1);if(p%w<w-1)Visit(p+1);if(p>=w)Visit(p-w);if(p<wet.Length-w)Visit(p+w);}largest=Math.Max(largest,size);total+=size;}MessageBox.Show(this,$"Wet cells: {total}\n4-connected components: {components}\nLargest: {largest}\nSeparate lakes may be intentional. Offline only.");}
    protected override void Dispose(bool disposing){if(disposing)mask?.Dispose();base.Dispose(disposing);}
}
