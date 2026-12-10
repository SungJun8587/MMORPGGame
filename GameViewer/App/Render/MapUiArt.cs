using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
namespace GameViewer.App.Render {
 internal static class MapUiArt {
  private static readonly Dictionary<string,Bitmap> Cache = new Dictionary<string,Bitmap>();
  internal static Bitmap Get(string name) {
   lock(Cache) { Bitmap b; if(Cache.TryGetValue(name,out b)) return b;
    try { b=GfxImages.LoadCopy(Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"Assets","mapui",name+".png")); } catch(Exception) { b=null; }
    Cache[name]=b; return b; }
  }
  internal static void Draw(IGfx g,string name,RectangleF rect) {
   Bitmap b=Get(name); if(b!=null && rect.Width>0 && rect.Height>0) g.DrawImage(b,rect,new RectangleF(0,0,b.Width,b.Height),GraphicsUnit.Pixel,null);
  }
 }
}
