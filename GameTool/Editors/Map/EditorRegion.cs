using System;
using System.Collections.Generic;
using OpenTK.Mathematics;
using System.Windows.Forms;

namespace Game.MapEditor;

public sealed partial class EditorWindow
{
    private enum RegionMode { None, Select, Paste }
    private RegionMode _regionMode;
    private (int X, int Y)? _regionStart;
    private (int X, int Y, int W, int H)? _region;
    private (int W, int H, ushort[] Tiles, byte[] Blocks)? _regionClipboard;
    private bool _regionTiles = true, _regionBlocks = true;
    private const int RegionCellLimit = 1000000;

    private void BeginRegionSelect() { _regionStart = null; _regionMode = RegionMode.Select; Say("영역 선택: 시작 셀과 끝 셀을 클릭하세요 (Esc 취소)"); }
    private void ClearRegion() { _regionStart = null; _region = null; _regionMode = RegionMode.None; }
    private void CopyRegion()
    {
        if (_region is not { } r) { Say("먼저 영역을 선택하세요"); return; }
        if ((long)r.W*r.H > RegionCellLimit) { Say("영역 최대 100만 셀"); return; }
        var tiles = new ushort[r.W*r.H]; var blocks = new byte[tiles.Length];
        for(int y=0;y<r.H;y++) { int i=(r.Y+y)*_map.Width+r.X; Array.Copy(_map.Tiles,i,tiles,y*r.W,r.W); Array.Copy(_map.Blocked,i,blocks,y*r.W,r.W); }
        _regionClipboard=(r.W,r.H,tiles,blocks); _regionMode=RegionMode.None; _regionStart=null;
        Say($"영역 복사: {r.W} x {r.H}");
    }
    private enum RegionTransform { Clockwise, HalfTurn, CounterClockwise, FlipHorizontal, FlipVertical }

    // Transform clipboard only; the map and its undo history remain untouched.
    private void TransformRegion(RegionTransform transform)
    {
        if (Editing || _panning) return;
        if (_regionClipboard is not { } source) { Say("먼저 영역을 복사하세요"); return; }
        bool swap = transform == RegionTransform.Clockwise || transform == RegionTransform.CounterClockwise;
        int w = swap ? source.H : source.W, h = swap ? source.W : source.H;
        var tiles = new ushort[source.Tiles.Length];
        var blocks = new byte[source.Blocks.Length];
        for (int y = 0; y < source.H; y++)
        for (int x = 0; x < source.W; x++)
        {
            (int dx, int dy) = transform switch
            {
                RegionTransform.Clockwise => (source.H - 1 - y, x),
                RegionTransform.HalfTurn => (source.W - 1 - x, source.H - 1 - y),
                RegionTransform.CounterClockwise => (y, source.W - 1 - x),
                RegionTransform.FlipHorizontal => (source.W - 1 - x, y),
                RegionTransform.FlipVertical => (x, source.H - 1 - y),
                _ => (x, y)
            };
            int from = y * source.W + x, to = dy * w + dx;
            tiles[to] = source.Tiles[from];
            blocks[to] = source.Blocks[from];
        }
        _regionClipboard = (w, h, tiles, blocks);
        _regionStart = null;
        _regionMode = RegionMode.Paste;
        Say($"영역 변환: {w} x {h} — 대상 좌상단 셀 클릭 (Esc 취소)");
    }

    private void BeginRegionPaste()
    {
        if (!_regionClipboard.HasValue) { Say("먼저 영역을 복사하세요"); return; }
        _regionStart=null; _regionMode=RegionMode.Paste; Say("붙여넣기: 대상 좌상단 셀 클릭 (Esc 취소)");
    }
    private bool RegionClick(bool left, bool right)
    {
        if (_regionMode == RegionMode.None) return false;
        if (right) { _regionMode=RegionMode.None; _regionStart=null; return true; }
        if (!left) return true;
        var p=MouseCell(); if (!_map.InBounds(p.X,p.Y)) return true;
        if (_regionMode == RegionMode.Select)
        {
            if (_regionStart is not { } a) { _regionStart=p; return true; }
            _region=(Math.Min(a.X,p.X),Math.Min(a.Y,p.Y),Math.Abs(a.X-p.X)+1,Math.Abs(a.Y-p.Y)+1);
            _regionStart=null; _regionMode=RegionMode.None; Say($"영역 선택: {_region.Value.W} x {_region.Value.H}");
        }
        else PasteRegion(p.X,p.Y);
        return true;
    }
    private void PasteRegion(int x,int y)
    {
        if (_regionClipboard is not { } s) return;
        bool tiles=_regionTiles, blocks=_regionBlocks;
        if (!tiles && !blocks) { Say("붙여넣을 레이어를 선택하세요"); return; }
        if ((tiles && !AllowLayer(Tool.Tile)) || (blocks && !AllowLayer(Tool.Block))) return;
        if (x<0 || y<0 || s.W>_map.Width-x || s.H>_map.Height-y) { Say("맵 경계를 벗어납니다"); return; }
        var changes=new List<(int I,ushort A,byte B,ushort C,byte D)>();
        for(int dy=0;dy<s.H;dy++) for(int dx=0;dx<s.W;dx++) {
            int i=(y+dy)*_map.Width+x+dx,j=dy*s.W+dx;
            ushort a=_map.Tiles[i],c=tiles?s.Tiles[j]:a; byte b=_map.Blocked[i],d=blocks?s.Blocks[j]:b;
            if(a!=c || b!=d) changes.Add((i,a,b,c,d));
        }
        if(changes.Count==0) { Say("변경할 셀이 없습니다"); return; }
        if(MessageBox.Show($"{s.W} x {s.H}, 변경 셀 {changes.Count:N0}개. 붙여넣겠습니까?\n오브젝트, 스폰, 경관은 유지됩니다.","영역 붙여넣기",MessageBoxButtons.YesNo,MessageBoxIcon.Warning,MessageBoxDefaultButton.Button2)!=DialogResult.Yes) return;
        void Apply(bool redo) { foreach(var c in changes) { if(c.A!=c.C) SetCell(false,c.I,redo?c.C:c.A); if(c.B!=c.D) SetCell(true,c.I,redo?c.D:c.B); } }
        Apply(true); _history.Push(()=>Apply(false),()=>Apply(true), changes.Count * 48L); _dirtyFile=true;
        _region=(x,y,s.W,s.H); _regionMode=RegionMode.None; Say($"영역 붙여넣기 완료: {changes.Count:N0}셀 (Ctrl+Z 취소)");
    }
    private void DrawRegion(Batch b,float px)
    {
        var r=_region; bool valid=true;
        if (_regionMode!=RegionMode.None && IsFocused && !OverPanel()) {
            var p=MouseCell();
            if(_regionMode==RegionMode.Select && _regionStart is {} a && _map.InBounds(p.X,p.Y)) r=(Math.Min(a.X,p.X),Math.Min(a.Y,p.Y),Math.Abs(a.X-p.X)+1,Math.Abs(a.Y-p.Y)+1);
            if(_regionMode==RegionMode.Paste && _regionClipboard is {} s) { r=(p.X,p.Y,s.W,s.H); valid=_map.InBounds(p.X,p.Y)&&s.W<=_map.Width-p.X&&s.H<=_map.Height-p.Y&&(_regionTiles||_regionBlocks)&&!(_regionTiles&&_lockTile)&&!(_regionBlocks&&_lockBlock); }
        }
        if(r is not {} v) return;
        float t=_map.TileSize; var color=valid?new Color4(.2f,.85f,1f,1f):new Color4(1f,.25f,.2f,1f);
        b.Texture(0); b.Rect(v.X*t,v.Y*t,v.W*t,v.H*t,new Color4(color.R,color.G,color.B,.15f)); b.RectOutline(v.X*t,v.Y*t,v.W*t,v.H*t,2*px,color);
    }
}
