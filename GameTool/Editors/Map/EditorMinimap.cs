using System;
using System.Collections.Generic;
using OpenTK.Graphics.OpenGL4;
using OpenTK.Mathematics;
using OpenTK.Windowing.GraphicsLibraryFramework;

namespace Game.MapEditor;

public sealed partial class EditorWindow
{
    private bool _miniVisible = true, _miniDrag, _miniSpawns = true, _miniChunks;
    private int _miniTexture;
    private double _miniRefresh = -1;
    private bool _miniDirty = true;
    private byte[] _miniPixels = Array.Empty<byte>();
    private int _miniWidth, _miniHeight;
    private int MiniHeight => Math.Min(_layoutMini, Math.Max(140, ContentBottom-InspectorTop-180));
    private bool MiniActive => InspectorActive && _miniVisible && ContentBottom - InspectorTop >= 410 && _map.Width > 0 && _map.Height > 0;
    private int MiniTop => ContentBottom - MiniHeight;
    private (float X,float Y,float W,float H) MiniBounds()
    {
        float scale = Math.Min((InspectorWidth-16f)/_map.Width, (MiniHeight-44f)/_map.Height);
        float w=_map.Width*scale,h=_map.Height*scale;
        return (InspectorX+(InspectorWidth-w)/2,MiniTop+30+(MiniHeight-44-h)/2,w,h);
    }
    private bool OverMini() => MiniActive && OverInspector() && MouseState.Position.Y >= MiniTop;
    private void MiniNavigate()
    {
        var r=MiniBounds();
        _cam.X=Math.Clamp((MouseState.Position.X-r.X)/r.W,0f,1f)*_map.WorldWidth;
        _cam.Y=Math.Clamp((MouseState.Position.Y-r.Y)/r.H,0f,1f)*_map.WorldHeight;
    }
    private void ClickMini()
    {
        if(MouseState.Position.Y < MiniTop+28) { int slot=(int)(MouseState.Position.X-InspectorX)*3/InspectorWidth; if(slot==0) Fit(); else if(slot==1) _miniSpawns=!_miniSpawns; else _miniChunks=!_miniChunks; return; }
        var r=MiniBounds(); var p=MouseState.Position;
        if(p.X<r.X || p.X>r.X+r.W || p.Y<r.Y || p.Y>r.Y+r.H)return;
        _miniDrag=true; MiniNavigate();
    }
    private void RefreshMini(Batch b)
    {
        // Fixed upper bound on sampling and uploads, including during live painting and undo.
        if(_miniTexture!=0 && (!_miniDirty || _clock<_miniRefresh))return;
        _miniRefresh=_clock+0.5;
        int w=Math.Min(256,_map.Width),h=Math.Min(256,_map.Height);
        var colors=new Dictionary<int,int>(); foreach(var d in _map.TileDefs)colors[d.Id]=d.Color;
        if (_miniPixels.Length != w*h*4) _miniPixels = new byte[w*h*4];
        var pixels = _miniPixels;
        for(int y=0;y<h;y++)for(int x=0;x<w;x++) {
            int sx=(int)((x+.5)*_map.Width/w),sy=(int)((y+.5)*_map.Height/h);
            int idx=sy*_map.Width+sx; int c=colors.TryGetValue(_map.Tiles[idx],out int rgb)?rgb:0x444444;
            int i=(y*w+x)*4; pixels[i]=(byte)(c>>16);pixels[i+1]=(byte)(c>>8);pixels[i+2]=(byte)c;pixels[i+3]=255;
        }
        b.Flush(); if(_miniTexture==0)_miniTexture=GL.GenTexture(); GL.BindTexture(TextureTarget.Texture2D,_miniTexture);
        var pin=System.Runtime.InteropServices.GCHandle.Alloc(pixels,System.Runtime.InteropServices.GCHandleType.Pinned);
        try {
            if (_miniWidth != w || _miniHeight != h) {
                GL.TexImage2D(TextureTarget.Texture2D,0,PixelInternalFormat.Rgba,w,h,0,PixelFormat.Rgba,PixelType.UnsignedByte,pin.AddrOfPinnedObject());
                _miniWidth=w; _miniHeight=h;
            } else GL.TexSubImage2D(TextureTarget.Texture2D,0,0,0,w,h,PixelFormat.Rgba,PixelType.UnsignedByte,pin.AddrOfPinnedObject());
            _miniDirty=false;
        } finally { pin.Free(); }
        GL.TexParameter(TextureTarget.Texture2D,TextureParameterName.TextureMinFilter,(int)TextureMinFilter.Nearest);
        GL.TexParameter(TextureTarget.Texture2D,TextureParameterName.TextureMagFilter,(int)TextureMagFilter.Nearest);
    }
    private void DrawMini(Batch b)
    {
        if(!MiniActive)return;
        RefreshMini(b); var r=MiniBounds(); b.Texture(0);
        b.Rect(InspectorX,MiniTop,InspectorWidth,MiniHeight,new Color4(.10f,.12f,.16f,1f));
        float bw=InspectorWidth/3f;
        for(int i=0;i<3;i++) { float x=InspectorX+i*bw; b.Rect(x+2,MiniTop+2,bw-4,24,new Color4(.22f,.28f,.36f,1f)); float cx=x+bw/2,cy=MiniTop+14; var c=i==1&&!_miniSpawns||i==2&&!_miniChunks?new Color4(.45f,.48f,.52f,1f):Color4.White; if(i==0)b.RectOutline(cx-8,cy-7,16,14,2,c); else if(i==1)b.CircleFill(cx,cy,5,12,c); else {b.RectOutline(cx-8,cy-8,16,16,1,c);b.Line(cx,cy-8,cx,cy+8,1,c);b.Line(cx-8,cy,cx+8,cy,1,c);} }
        b.Texture(_miniTexture);b.Sprite(r.X,r.Y,r.W,r.H,0,0,1,1,Color4.White);b.Texture(0);
        float X(float x)=>r.X+Math.Clamp(x/_map.WorldWidth,0f,1f)*r.W;
        float Y(float y)=>r.Y+Math.Clamp(y/_map.WorldHeight,0f,1f)*r.H;
        if(_miniChunks) { float step=ChunkRenderer.Size*_map.TileSize; var c=new Color4(1f,1f,1f,.25f); if(step>0){for(float x=step;x<_map.WorldWidth;x+=step)b.Line(X(x),r.Y,X(x),r.Y+r.H,1,c);for(float y=step;y<_map.WorldHeight;y+=step)b.Line(r.X,Y(y),r.X+r.W,Y(y),1,c);} }
        if(_miniSpawns)foreach(var s in _map.Spawns)if(s.X>=0&&s.X<=_map.WorldWidth&&s.Y>=0&&s.Y<=_map.WorldHeight)b.CircleFill(X(s.X),Y(s.Y),2,8,new Color4(1f,.7f,.2f,1f));
        foreach(var v in _viewBookmarks.Values)b.Rect(X(v.X)-2,Y(v.Y)-2,4,4,new Color4(.2f,.9f,1f,1f));
        _cam.Bounds(out float x0,out float y0,out float x1,out float y1);
        float a=X(x0),d=Y(y0),w=X(x1)-a,h=Y(y1)-d;
        if(w>0&&h>0){b.Rect(a,d,w,h,new Color4(1f,1f,1f,.12f));b.RectOutline(a,d,w,h,1,Color4.White);}
    }
    private void DisposeMini(){if(_miniTexture!=0){GL.DeleteTexture(_miniTexture);_miniTexture=0;_miniWidth=_miniHeight=0;_miniDirty=true;}}
}
