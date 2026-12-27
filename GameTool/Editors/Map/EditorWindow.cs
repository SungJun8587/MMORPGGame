// EditorWindow.cs : 맵 에디터 창. 도구 4개(타일 칠하기 / 차단 칠하기 / 오브젝트 배치 / 스폰 영역), 카메라, 실행 취소, 저장, 내보내기.
// 글자 그리기 없이 쓰도록 화면 아래 팔레트는 색/그림 칸이고, 상태(도구, 좌표, 개수, 메시지)는 창 제목줄에 보인다.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Game.MapCore;
using OpenTK.Graphics.OpenGL4;
using OpenTK.Mathematics;
using OpenTK.Windowing.Common;
using OpenTK.Windowing.Desktop;
using OpenTK.Windowing.GraphicsLibraryFramework;

namespace Game.MapEditor;

public enum Tool { Tile = 0, Block = 1, Object = 2, Spawn = 3, Select = 4, Forest = 5 }

/// <summary>타일/차단 칠하기 방식: 붓, 선, 사각형(테두리/채움), 타원(테두리/채움), 영역 채우기.</summary>
public enum Shape { Brush = 0, Line = 1, Rect = 2, RectFill = 3, Ellipse = 4, EllipseFill = 5, Fill = 6 }

public sealed partial class EditorWindow : GameWindow
{
    private readonly MapFile _map;
    private readonly string _mapPath;
    private readonly string? _dataDir;
    private readonly string? _atlasPath;
    private readonly Camera _cam = new Camera();
    private (float X, float Y)? _auditFocus;
    public void FocusAuditLocation(float x, float y)
    {
        if (!float.IsFinite(x) || !float.IsFinite(y) || x < 0 || y < 0 || x >= _map.WorldWidth || y >= _map.WorldHeight)
            return;
        _auditFocus = (x, y);
        _cam.X = x;
        _cam.Y = y;
        _cam.SetZoom(Math.Max(_cam.Zoom, 2f));
    }
    private readonly EditHistory _history = new EditHistory();
    private double _backupAt;
    private bool _backupFailed;
    private long _backupRevision = -1;
    public void MarkRecovered()
    {
        // Recovery opens a fresh editor history but must remain unsaved until
        // the user explicitly saves the restored map.
        _history.Clear();
        _history.MarkRecovered();
        _dirtyFile = true;

        // Take a fresh recovery snapshot on the next safe update instead of
        // waiting for the normal 60-second interval after opening the editor.
        // BackupRecovery already defers snapshots while an edit is active.
        _backupAt = double.NegativeInfinity;
        _backupFailed = false;
        _backupRevision = -1;
    }
    private readonly List<MapObject> _sorted = new List<MapObject>();
    private readonly List<string> _templateNames = new List<string>();

    private Shader? _shader;
    private Batch? _batch;
    private ChunkRenderer? _chunks;
    private LandscapeRenderer? _landscape;
    private LandscapeDiagnostics? _diagnostics;
    private bool _showLandscape = true;
    private bool _showSpawns = true, _showChunkGrid;
    private (int X, int Y)? _selectedChunk;
    private (int Width, int Height, ushort[] Tiles, byte[] Blocks)? _chunkClipboard;

    private void ChunkCommand(Keys key)
    {
        if (OverPanel()) { Say("Move pointer onto map"); return; }
        var (cx, cy) = MouseCell();
        if (!_map.InBounds(cx, cy)) return;
        int size = ChunkRenderer.Size, x = cx / size * size, y = cy / size * size;
        int w = Math.Min(size, _map.Width - x), h = Math.Min(size, _map.Height - y);
        _selectedChunk = (x, y); _showChunkGrid = true;
        if (key == Keys.I)
        {
            int blocked = 0, tileDiff = 0, blockDiff = 0, pairs = 0;
            void Compare(int a, int b, int c, int d)
            {
                if (!_map.InBounds(c,d)) return;
                int i = b * _map.Width + a, j = d * _map.Width + c;
                pairs++; if (_map.Tiles[i] != _map.Tiles[j]) tileDiff++;
                if (_map.Blocked[i] != _map.Blocked[j]) blockDiff++;
            }
            for (int dy=0;dy<h;dy++) { for(int dx=0;dx<w;dx++) if(_map.Blocked[(y+dy)*_map.Width+x+dx]!=0) blocked++; Compare(x,y+dy,x-1,y+dy); Compare(x+w-1,y+dy,x+w,y+dy); }
            for(int dx=0;dx<w;dx++) { Compare(x+dx,y,x+dx,y-1); Compare(x+dx,y+h-1,x+dx,y+h); }
            System.Windows.Forms.MessageBox.Show($"Chunk {x/size},{y/size} | cells {x},{y} | {w}x{h}\nBlocked: {blocked}/{w*h}\nBoundary pairs: {pairs}\nTile differences: {tileDiff}\nCollision differences: {blockDiff}\nDifferences are diagnostic only, not necessarily errors.", "Chunk inspection");
            return;
        }
        if (key == Keys.C)
        {
            var tiles = new ushort[w*h]; var blocks = new byte[w*h];
            for(int dy=0;dy<h;dy++) for(int dx=0;dx<w;dx++) { int i=(y+dy)*_map.Width+x+dx; tiles[dy*w+dx]=_map.Tiles[i]; blocks[dy*w+dx]=_map.Blocked[i]; }
            _chunkClipboard=(w,h,tiles,blocks); Say($"Copied chunk {x/size},{y/size}"); return;
        }
        if (!AllowLayer(Tool.Tile) || !AllowLayer(Tool.Block)) return;
        if (!_chunkClipboard.HasValue) { Say("Copy a chunk first"); return; }
        var source = _chunkClipboard.Value;
        if(source.Width!=w || source.Height!=h) { Say("Chunk dimensions differ"); return; }
        if(System.Windows.Forms.MessageBox.Show($"Replace logical tiles and collision at chunk {x/size},{y/size}? Objects, spawns and landscape PNGs are unchanged.", "Paste chunk", System.Windows.Forms.MessageBoxButtons.YesNo, System.Windows.Forms.MessageBoxIcon.Warning, System.Windows.Forms.MessageBoxDefaultButton.Button2)!=System.Windows.Forms.DialogResult.Yes) return;
        var changes = new List<(int Index, ushort OldTile, byte OldBlock, ushort NewTile, byte NewBlock)>();
        for(int dy=0;dy<h;dy++) for(int dx=0;dx<w;dx++) { int i=(y+dy)*_map.Width+x+dx, j=dy*w+dx; if(_map.Tiles[i]!=source.Tiles[j] || _map.Blocked[i]!=source.Blocks[j]) changes.Add((i,_map.Tiles[i],_map.Blocked[i],source.Tiles[j],source.Blocks[j])); }
        if(changes.Count==0) { Say("Chunk already identical"); return; }
        void Apply(bool redo) { foreach(var c in changes) { SetCell(false,c.Index,redo?c.NewTile:c.OldTile); SetCell(true,c.Index,redo?c.NewBlock:c.OldBlock); } }
        Apply(true); _history.Push(()=>Apply(false),()=>Apply(true), changes.Count * 48L); _dirtyFile=true; Say("Chunk pasted; Ctrl+Z to undo");
    }

    private bool Editing => _stroke != null || _shapeActive || _dragOrigin != null || _marquee || _forestDrag;
    private MouseButton? _editButton, _panButton;
    private bool _showShadows = true;
    private int _lightMode = 0;
    private static readonly string[] LightNames = { "Original", "Day", "Sunset", "Night" };
    private AtlasInfo? _atlas;

    private Tool _tool = Tool.Tile;
    private int _palettePage;
    private int _tileIdx, _tplIdx, _brush = 1;
    private uint _monsterId = 1, _spawnCount = 5;
    private float _spawnRadius = 10f;
    private bool _showGrid = true, _showCollision = true, _showObjects = true, _snap;
    private bool _dirtyFile, _sortedStale = true, _panning;
    private string _msg = "";
    private double _msgUntil, _clock, _titleAt;

    // 선택 도구: 선택한 오브젝트, 끌어 옮기는 중의 시작 위치, 상자 선택
    private readonly List<MapObject> _selection = new List<MapObject>();
    private Dictionary<MapObject, (float X, float Y)>? _dragOrigin;
    private float _dragStartX, _dragStartY;
    private bool _marquee, _marqueeAdd;
    private float _marqueeX, _marqueeY;
    // 숲 도구: 사각형을 끌어 채우거나(좌) 지운다(우)
    private bool _forestDrag, _forestErase;
    private bool _roundBrush, _eraseAllObjects;
    private float _forestX, _forestY, _forestDensity = 2f;
    private int _forestSeed = 1;
    private float _ghostRot;
    // 칠하기 도형: 끌어서 정하는 모양(놓을 때 한 번에 적용)
    private Shape _shape = Shape.Brush;
    private bool _shapeActive, _shapeBlock;
    private int _shapeValue, _shapeX, _shapeY;
    // 아틀라스 팔레트(F2): 스프라이트를 눌러 타일 종류/오브젝트 템플릿에 지정한다
    private bool _atlasPanel;
    private float _atlasScroll;
    private string _hoverSprite = "";
    private List<string>? _atlasNames;

    // 칠하기 한 획: 바뀐 칸의 (옛 값, 새 값). 마우스를 떼면 되돌리기 한 건으로 묶는다.
    private Dictionary<int, (int Old, int New)>? _stroke;
    private bool _strokeBlock;
    private int _strokeValue;
    private (int X, int Y)? _lastBrushCell;
    private int? _terrainMask;

    public EditorWindow(MapFile map, string mapPath, string? dataDir, string? atlasPath)
        : base(GameWindowSettings.Default, new NativeWindowSettings
        {
            ClientSize = new Vector2i(1400, 900),
            Title = "MapEditor",
            APIVersion = new Version(3, 3),
            Profile = ContextProfile.Core,
            Flags = ContextFlags.ForwardCompatible,
        })
    {
        _map = map; _mapPath = mapPath; _dataDir = dataDir; _atlasPath = atlasPath;
        RefreshTemplateNames();
    }

    // ------------------------------------------------------------------ 시작/끝

    protected override void OnLoad()
    {
        base.OnLoad();
        try
        {
        _shader = new Shader(); _batch = new Batch(); _chunks = new ChunkRenderer();
        if (LandscapeLayout.Supports(_map))
        {
            string maps = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(_mapPath))!;
            _landscape = new LandscapeRenderer(System.IO.Path.Combine(maps, "Zone1", "Ground"));
        }
        GL.Enable(EnableCap.Blend);
        GL.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
        if (_atlasPath != null && System.IO.File.Exists(_atlasPath))
        {
            _atlas = AtlasInfo.Load(_atlasPath, out string err);
            if (_atlas == null) Say("atlas not loaded: " + err);
        }
        _cam.Width = Math.Max(1, ClientSize.X); _cam.Height = Math.Max(1, ClientSize.Y);
        Fit();
        LoadEditorLayout();
        Console.WriteLine(Help);
        InstallEditorMenu();
        }
        catch { ReleaseEditorResources(); throw; }
    }

    protected override void OnUnload()
    {
        try { SaveEditorLayout(); }
        finally { try { ReleaseEditorResources(); } finally { base.OnUnload(); } }
    }

    private void ReleaseEditorResources()
    {
        DisposeStatus();
        DisposeMini();
        DisposeInspector();
        _editorMenu?.Dispose(); _editorMenu = null;
        _landscape?.Dispose(); _atlas?.Tex.Dispose();
        _chunks?.Dispose(); _batch?.Dispose(); _shader?.Dispose();
        _landscape = null; _atlas = null; _chunks = null; _batch = null; _shader = null;
    }

    protected override void OnResize(ResizeEventArgs e)
    {
        base.OnResize(e);
        GL.Viewport(0, 0, e.Width, e.Height);
        _cam.Width = Math.Max(1, e.Width); _cam.Height = Math.Max(1, e.Height);
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        EndStroke();
        if (_dragOrigin != null) SelectUp();
        _shapeActive = _forestDrag = _marquee = false;
        _editButton = null; _panning = false;
        if (_dirtyFile) {
            var result=System.Windows.Forms.MessageBox.Show("Save map changes before closing?","MapEditor",System.Windows.Forms.MessageBoxButtons.YesNoCancel,System.Windows.Forms.MessageBoxIcon.Warning);
            if(result==System.Windows.Forms.DialogResult.Cancel){e.Cancel=true;return;}
            if(result==System.Windows.Forms.DialogResult.Yes){Save();if(_dirtyFile){e.Cancel=true;return;}}
        }
        base.OnClosing(e);
    }

    private const string Help =
        "MapEditor keys:\n" +
        "  Tab: editing workspace / coordinate navigation / tile replacement; Esc: cancel active gesture\n" +
        "  Ctrl+C copy region; Ctrl+V paste region; Ctrl+Shift+I inspect chunk; Ctrl+Shift+C copy; Ctrl+Shift+V paste\n" +
        "  F1 help; F9 spawn overlay; F10 32x32 chunk grid; F11 focus selection; F12 clean preview\n" +
        "  Ctrl+J landscape diagnostics; Ctrl+Shift+J details; Ctrl+L landscape groups; F3 authored landscape / logical tiles; F4 shadows; F5 lighting; G grid; B collision; O objects\n" +
        "  1 tile  2 block  3 object  4 spawn  5 select  6 forest   | LMB paint/place, RMB erase/delete\n" +
        "  select: click/box (Shift adds), drag moves, R rotate (Shift: back), , . scale, Del delete, Ctrl+D copy, Ctrl+A all, Esc clear\n" +
        "  forest: LMB drag plants templates with a ScatterWeight, RMB drag clears selected template, F8 all-object eraser, [ ] density\n" +
        "  Middle drag or Space+LMB: pan   Wheel: zoom   WASD/arrows: move   Home: fit map\n" +
        "  P picks terrain under cursor; M toggles terrain replacement mask (tile tool only)\n" +
        "  F7 round/square brush; T cycles the paint shape for tile/block: brush, line, rect, filled rect, ellipse, filled ellipse, fill (Shift+T back); line width = brush size\n" +
        "  [ ] brush size (spawn: radius)   PageUp/PageDown: previous/next tile, template, monster id   -/=: spawn count\n" +
        "  F6 object/group properties; Ctrl+G group layout; Ctrl+F thumbnail browser\n" +
        "  F2 sprite palette: click a sprite to assign it to the current tile (tool 1) or template (tool 3/5), RMB clears, wheel scrolls\n" +
        "  G grid  B collision  O objects  N snap to half tile\n" +
        "  Ctrl+Z undo  Ctrl+Y / Ctrl+Shift+Z redo  Ctrl+S save  Ctrl+Shift+S recovery snapshot  Ctrl+E export to World.xlsx (Block, Spawn)  Ctrl+Shift+E write Block.json/Spawn.json directly";

    private void Say(string m) { _msg = m; _msgUntil = _clock + 5; Console.WriteLine(m); }

    private void Fit()
    {
        _cam.X = _map.WorldWidth * 0.5f; _cam.Y = _map.WorldHeight * 0.5f;
        _cam.SetZoom(Math.Min(_cam.Width / Math.Max(1f, _map.WorldWidth), _cam.Height / Math.Max(1f, _map.WorldHeight)) * 0.95f);
        if (_auditFocus is { } focus) { _cam.X = focus.X; _cam.Y = focus.Y; _cam.SetZoom(Math.Max(_cam.Zoom, 2f)); }
    }

    private void FocusSelection()
    {
        if (_selection.Count == 0) { Fit(); return; }
        float x0 = float.MaxValue, y0 = float.MaxValue, x1 = float.MinValue, y1 = float.MinValue;
        foreach (var o in _selection)
        {
            if (!ObjectBounds(o, out float x, out float y, out float w, out float h)) continue;
            x0 = Math.Min(x0, x); y0 = Math.Min(y0, y);
            x1 = Math.Max(x1, x + w); y1 = Math.Max(y1, y + h);
        }
        if (x0 > x1) return;
        _cam.X = (x0 + x1) / 2; _cam.Y = (y0 + y1) / 2;
        _cam.SetZoom(Math.Min(_cam.Width / Math.Max(_map.TileSize, x1-x0), _cam.Height / Math.Max(_map.TileSize, y1-y0)) * 0.7f);
    }

    private bool OverPanel() => OverMini() || LayoutGrip() != 0 || _layoutDrag != 0 || OverStatus() || OverToolbar() || OverInspector() || OverLeftPalette() || InPalette(MouseState.Position.Y) || (_atlasPanel && InAtlasPanel(MouseState.Position.X, MouseState.Position.Y));

    private void RefreshTemplateNames()
    {
        _templateNames.Clear();
        _templateNames.AddRange(_map.Templates.Keys);
        _templateNames.Sort(StringComparer.Ordinal);
        if (_tplIdx >= _templateNames.Count) _tplIdx = 0;
    }

    private TileDef? CurrentTile() { return _tileIdx >= 0 && _tileIdx < _map.TileDefs.Count ? _map.TileDefs[_tileIdx] : null; }
    private ObjectTemplate? CurrentTemplate() { return _tplIdx >= 0 && _tplIdx < _templateNames.Count ? _map.Templates[_templateNames[_tplIdx]] : null; }

    // ------------------------------------------------------------------ 입력

    private (float X, float Y) MouseWorld()
    {
        _cam.ScreenToWorld(MouseState.Position.X, MouseState.Position.Y, out float wx, out float wy);
        if (_snap) { float h = _map.TileSize * 0.5f; wx = MathF.Round(wx / h) * h; wy = MathF.Round(wy / h) * h; }
        return (wx, wy);
    }

    private (int X, int Y) MouseCell()
    {
        _cam.ScreenToWorld(MouseState.Position.X, MouseState.Position.Y, out float wx, out float wy);
        return ((int)MathF.Floor(wx / _map.TileSize), (int)MathF.Floor(wy / _map.TileSize));
    }

    private struct PaletteItem { public float X, Y, W, H; public int Index; }

    private List<PaletteItem> Palette()
    {
        if (_layoutFocus) return new List<PaletteItem>();
        if (LeftPaletteActive) return LeftTiles();
        List<PaletteItem> items = new List<PaletteItem>();
        int count = _tool == Tool.Tile ? _map.TileDefs.Count : _tool == Tool.Object ? _templateNames.Count : 0;
        float size = _tool == Tool.Object ? 64f : 30f, gap = 6f;
        int cols=Math.Max(1,(int)((_cam.Width-24f+gap)/(size+gap)));
        int capacity=cols*2;
        _palettePage=Math.Clamp(_palettePage,0,Math.Max(0,(count-1)/capacity));
        int start=_palettePage*capacity;
        for(int i=start;i<Math.Min(count,start+capacity);i++) {
            int j=i-start;
            items.Add(new PaletteItem { X=12f+(j%cols)*(size+gap),Y=ContentBottom-12f-size-(j/cols)*(size+gap),W=size,H=size,Index=i });
        }
        return items;
    }

    private bool PaletteClick(float sx, float sy)
    {
        foreach (PaletteItem p in Palette())
        {
            if (sx >= p.X && sx < p.X + p.W && sy >= p.Y && sy < p.Y + p.H)
            {
                if (_tool == Tool.Tile) _tileIdx = p.Index; else _tplIdx = p.Index;
                return true;
            }
        }
        return false;
    }

    private bool InPalette(float y) {
        if (LeftPaletteActive) return false;
        var items=Palette(); if(items.Count==0)return false;
        float top=float.MaxValue;foreach(var p in items)top=Math.Min(top,p.Y);
        return y>=top-10f;
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        if (!IsFocused || Editing || _panning || _miniDrag) return;
        if (_layoutDrag != 0 || LayoutGrip() != 0) return;
        if (OverStatus()) return;
        if (OverToolbar()) return;
        if (OverMini()) { if (!Editing && !_panning && !_miniDrag) _cam.SetZoom(_cam.Zoom * MathF.Pow(1.18f,e.OffsetY)); return; }
        if (OverInspector()) { ScrollInspector(e.OffsetY); return; }
        if (Editing || _panning) return;
        if (_atlasPanel && InAtlasPanel(MouseState.Position.X, MouseState.Position.Y)) { _atlasScroll = Math.Max(0f, _atlasScroll - e.OffsetY * 60f); return; }
        if (OverLeftPalette()) { _tilePage = Math.Max(0, _tilePage + (e.OffsetY < 0 ? 1 : -1)); return; }
        if(InPalette(MouseState.Position.Y)){_palettePage=Math.Max(0,_palettePage+(e.OffsetY<0?1:-1));Palette();return;}
        _cam.ZoomAt(MouseState.Position.X, MouseState.Position.Y, MathF.Pow(1.18f, e.OffsetY));
    }

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        base.OnMouseDown(e);
        if (!IsFocused || _miniDrag) return;
        if (_layoutDrag != 0) return;
        if (!Editing && !_panning && !_miniDrag && LayoutGrip() is int grip && grip != 0) { if(e.Button == MouseButton.Left) _layoutDrag = grip; return; }
        if (OverStatus()) return;
        if (OverToolbar()) { if (!Editing && !_panning && e.Button == MouseButton.Left) ClickToolbar(); return; }
        if (Editing || _panning) return;
        if (_miniDrag) return;
        if (OverMini()) { if (e.Button == MouseButton.Left) ClickMini(); return; }
        if (OverInspector()) { if (e.Button == MouseButton.Left) ClickInspector(); return; }
        if (OverLeftPalette() && !(_atlasPanel && InAtlasPanel(MouseState.Position.X, MouseState.Position.Y))) { if (e.Button == MouseButton.Left || e.Button == MouseButton.Right) ClickLeftPalette(e.Button == MouseButton.Right); return; }
        if (!OverPanel() && (e.Button == MouseButton.Middle || (e.Button == MouseButton.Left && KeyboardState.IsKeyDown(Keys.Space)))) { _panning = true; _panButton = e.Button; return; }
        if (_atlasPanel && (e.Button == MouseButton.Left || e.Button == MouseButton.Right) && InAtlasPanel(MouseState.Position.X, MouseState.Position.Y))
        {
            string? hit = SpriteAt(MouseState.Position.X, MouseState.Position.Y);
            if (hit != null) AssignSprite(e.Button == MouseButton.Right ? "" : hit);
            return;
        }
        if(InPalette(MouseState.Position.Y)){if(e.Button==MouseButton.Left)PaletteClick(MouseState.Position.X,MouseState.Position.Y);return;}
        if (_diagnostics != null)
        {
            if (e.Button == MouseButton.Left) { var (x,y)=MouseWorldRaw(); Say(_diagnostics.Select(x,y)); }
            return;
        }
        bool left = e.Button == MouseButton.Left, right = e.Button == MouseButton.Right;
        if (!left && !right) return;
        if (RegionClick(left, right)) return;
        if (!AllowLayer(_tool)) return;
        _editButton = e.Button;
        switch (_tool)
        {
            case Tool.Tile:
                if (left && CurrentTile() != null) { RememberTile(_tileIdx); StartPaint(false, CurrentTile()!.Id, true); }
                else if (right) StartPaint(false, _map.TileDefs.Count > 0 ? _map.TileDefs[0].Id : 0);        // 오른쪽: 첫 번째 타일(기본 바닥)로 되돌린다
                break;
            case Tool.Block: StartPaint(true, left ? 1 : 0); break;
            case Tool.Object: if (left) PlaceObject(); else DeleteObject(); break;
            case Tool.Spawn: if (left) PlaceSpawn(); else DeleteSpawn(); break;
            case Tool.Select: if (left) SelectDown(); break;
            case Tool.Forest: ForestDown(right); break;
        }
    }

    protected override void OnMouseUp(MouseButtonEventArgs e)
    {
        base.OnMouseUp(e);
        if (_layoutDrag != 0 && e.Button == MouseButton.Left) { _layoutDrag = 0; SaveEditorLayout(); return; }
        if (e.Button == MouseButton.Left && _miniDrag) { _miniDrag=false; return; }
        if (_panButton == e.Button) { _panning = false; _panButton = null; }
        if (_editButton != e.Button) return;
        _editButton = null;
        if (_stroke != null && !OverPanel()) ApplyStroke();
        EndStroke();
        if (OverPanel()) { _shapeActive = _forestDrag = _marquee = false; }
        EndShape();
        if (e.Button == MouseButton.Left) SelectUp();
        if (e.Button == MouseButton.Left || e.Button == MouseButton.Right) ForestUp();
    }

    protected override void OnKeyDown(KeyboardKeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (!IsFocused || e.Alt) return;
        // Only continuous adjustment and history commands accept key repeat.
        if (e.IsRepeat && !(e.Control ? e.Key is Keys.Z or Keys.Y : e.Key is Keys.LeftBracket or Keys.RightBracket or Keys.PageUp or Keys.PageDown or Keys.Minus or Keys.Equal or Keys.R or Keys.Comma or Keys.Period)) return;
        if (_layoutDrag != 0) return;
        if (e.Key == Keys.Escape && _regionMode != RegionMode.None) { _regionMode=RegionMode.None; _regionStart=null; return; }
        if (e.Key == Keys.Escape && Editing) { CancelGesture(); return; }
        if (_miniDrag) { if(e.Key==Keys.Escape)_miniDrag=false; return; }
        if (e.Key == Keys.Escape && _panning) { _panning = false; _panButton = null; return; }
        if (Editing || _panning) return;
        if (e.Key == Keys.Tab && !e.IsRepeat) { ShowWorkspace(); return; }
        if (e.Key == Keys.F1)
        {
            System.Windows.Forms.MessageBox.Show(Help, "Map editor shortcuts");
            return;
        }
        if (e.Control)
        {
            if (e.Shift && (e.Key == Keys.I || e.Key == Keys.C || e.Key == Keys.V)) { if (!e.IsRepeat) ChunkCommand(e.Key); }
            else if (!e.Shift && e.Key == Keys.C) { if (!e.IsRepeat) CopyRegion(); }
            else if (!e.Shift && e.Key == Keys.V) { if (!e.IsRepeat) BeginRegionPaste(); }
            else if (e.Key == Keys.F) SearchTemplate();
            else if (e.Key == Keys.S) { if (!e.IsRepeat) { if (e.Shift) BackupRecovery(true); else Save(); } }
            else if (e.Key == Keys.E) { if (e.Shift) ExportJson(); else ExportXlsx(); }
            else if (e.Key == Keys.Z) { ExecuteHistory(e.Shift); }
            else if (e.Key == Keys.Y) { ExecuteHistory(true); }
            else if (e.Key == Keys.D) { if (!e.IsRepeat) Duplicate(); }
            else if (e.Key == Keys.J && !e.IsRepeat)
            {
                if (e.Shift) _diagnostics?.ShowDetails(_cam);
                else if (_diagnostics != null) { _diagnostics = null; Say("Landscape diagnostics off"); }
                else if (_landscape != null)
                {
                    try { _diagnostics = LandscapeDiagnostics.Choose(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(_mapPath))!, "Zone1", "Ground")); if (_diagnostics != null) Say("Diagnostics: left click selects; Ctrl+Shift+J details; Ctrl+J exits"); }
                    catch (Exception ex) { System.Windows.Forms.MessageBox.Show(ex.Message, "Landscape diagnostics"); }
                }
            }
            else if (e.Key == Keys.L) { if (!e.IsRepeat) _landscape?.ChooseVisibility(); }
            else if (e.Key == Keys.G) { if (!e.IsRepeat) EditGroup(); }
            else if (e.Key == Keys.A && AllowLayer(Tool.Object)) { _selection.Clear(); _selection.AddRange(_map.Objects); _tool = Tool.Select; }
            return;
        }
        switch (e.Key)
        {
            case Keys.F9: _showSpawns = !_showSpawns; break;
            case Keys.F10: _showChunkGrid = !_showChunkGrid; break;
            case Keys.F11: FocusSelection(); break;
            case Keys.F12:
                bool clean = _showGrid || _showCollision || _showSpawns || _showChunkGrid;
                _showGrid = _showCollision = _showSpawns = !clean; _showChunkGrid = false; break;
            case Keys.F5: _lightMode = (_lightMode + 1) % LightNames.Length; Say("Lighting: " + LightNames[_lightMode]); break;
            case Keys.F4: _showShadows = !_showShadows; Say(_showShadows ? "Shadows on" : "Shadows off"); break;
            case Keys.F3: _showLandscape = !_showLandscape; Say(_showLandscape ? "Landscape on" : "Logical tiles"); break;
            case Keys.F7: _roundBrush = !_roundBrush; Say(_roundBrush ? "Round brush" : "Square brush"); break;
            case Keys.F8: _eraseAllObjects = !_eraseAllObjects; Say(_eraseAllObjects ? "WARNING: forest eraser removes ALL objects" : "Forest eraser: selected template only"); break;
            case Keys.F6: EditObjectProperties(); break;
            case Keys.F2: ToggleAtlasPanel(); break;
            case Keys.T: _shape = (Shape)(((int)_shape + (e.Shift ? 6 : 1)) % 7); Say("paint shape: " + _shape); break;
            case Keys.P:
                if (_tool == Tool.Tile && !OverPanel())
                {
                    var (tx, ty) = MouseCell();
                    if (_map.InBounds(tx, ty))
                    {
                        int id = _map.Tiles[ty * _map.Width + tx];
                        for (int i = 0; i < _map.TileDefs.Count; i++)
                            if (_map.TileDefs[i].Id == id) { _tileIdx = i; Say("Picked tile: " + id); break; }
                    }
                }
                break;
            case Keys.M:
                if (_tool == Tool.Tile && !e.IsRepeat)
                {
                    if (_terrainMask.HasValue) { _terrainMask = null; Say("Terrain mask off"); }
                    else if (!OverPanel())
                    {
                        var (tx, ty) = MouseCell();
                        if (_map.InBounds(tx, ty)) { _terrainMask = _map.Tiles[ty * _map.Width + tx]; Say("Terrain mask: " + _terrainMask); }
                    }
                }
                break;
            case Keys.D1: _tool = Tool.Tile; break;
            case Keys.D2: _tool = Tool.Block; break;
            case Keys.D3: _tool = Tool.Object; break;
            case Keys.D4: _tool = Tool.Spawn; break;
            case Keys.D5: _tool = Tool.Select; break;
            case Keys.D6: _tool = Tool.Forest; break;
            case Keys.R: Rotate(e.Shift ? -15f : 15f); break;
            case Keys.Comma: ScaleSelection(1f / 1.1f); break;
            case Keys.Period: ScaleSelection(1.1f); break;
            case Keys.Delete: DeleteSelection(); break;
            case Keys.Escape: ClearRegion(); _selection.Clear(); _selectedChunk = null; break;
            case Keys.G: _showGrid = !_showGrid; break;
            case Keys.B: _showCollision = !_showCollision; break;
            case Keys.O: _showObjects = !_showObjects; break;
            case Keys.N: _snap = !_snap; break;
            case Keys.Home: Fit(); break;
            case Keys.LeftBracket: if (_tool == Tool.Spawn) _spawnRadius = Math.Max(1f, _spawnRadius - 1f); else if (_tool == Tool.Forest) _forestDensity = Math.Max(0.25f, _forestDensity / 1.25f); else _brush = Math.Max(1, _brush - 1); break;
            case Keys.RightBracket: if (_tool == Tool.Spawn) _spawnRadius = Math.Min(200f, _spawnRadius + 1f); else if (_tool == Tool.Forest) _forestDensity = Math.Min(12f, _forestDensity * 1.25f); else _brush = Math.Min(32, _brush + 1); break;
            case Keys.PageUp: Cycle(-1); break;
            case Keys.PageDown: Cycle(1); break;
            case Keys.Minus: _spawnCount = Math.Max(1, _spawnCount - 1); break;
            case Keys.Equal: _spawnCount = Math.Min(999, _spawnCount + 1); break;
        }
    }

    private void SearchTemplate()
    {
        if(_stroke!=null || _dragOrigin!=null || _shapeActive || _forestDrag || _marquee)return;
        using var dialog = new TemplateBrowser(_map, _templateNames, _atlasPath);
        if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK && dialog.SelectedName is string name)
        {
            _tplIdx = _templateNames.IndexOf(name); _tool = Tool.Object;
            _palettePage = _tplIdx / (Math.Max(1,(int)((_cam.Width-24f+6f)/70f))*2);
            Say("Template: " + name);
        }
    }

    private void EditObjectProperties()
    {
        if (!AllowLayer(Tool.Object)) return;
        if (_stroke != null || _dragOrigin != null || _shapeActive || _forestDrag || _marquee) return;
        if (_selection.Count > 1) { EditGroup(); return; }
        if (_selection.Count == 0) { Say("Select objects (5), then F6"); return; }
        var o = _selection[0];
        var before = (o.X, o.Y, o.Rotation, o.Scale, o.Flip);
        using var dialog = new ObjectPropertiesDialog(o, _map);
        if (dialog.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;
        var after = dialog.Values;
        if (before == after) return;
        void Apply((float X,float Y,float Rotation,float Scale,bool Flip) v)
        { o.X=v.X; o.Y=v.Y; o.Rotation=v.Rotation; o.Scale=v.Scale; o.Flip=v.Flip; _sortedStale=true; _dirtyFile=true; }
        Apply(after); _history.Push(() => Apply(before), () => Apply(after));
        Say("Object properties updated");
    }

    private void EditGroup()
    {
        if (!AllowLayer(Tool.Object)) return;
        if (Editing || _selection.Count == 0) { Say("Select objects first (5)"); return; }
        using var dialog = new GroupLayoutDialog(_selection.Count, _map.TileSize);
        if (dialog.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;
        var objects = new List<MapObject>(_selection);
        var before = objects.ConvertAll(o => (X:o.X, Y:o.Y, Rotation:o.Rotation, Scale:o.Scale));
        var after = new List<(float X,float Y,float Rotation,float Scale)>(before);
        var order = new List<int>();
        for (int i=0;i<objects.Count;i++) order.Add(i);
        bool horizontal = dialog.Mode == 2;
        order.Sort((a,b) => { int c = (horizontal ? before[a].X : before[a].Y).CompareTo(horizontal ? before[b].X : before[b].Y); return c != 0 ? c : a.CompareTo(b); });
        var rng = new Random(dialog.Seed);
        for (int rank=0;rank<order.Count;rank++)
        {
            int i=order[rank]; var v=before[i];
            switch(dialog.Mode)
            {
                case 0: v.X=before[0].X; break;
                case 1: v.Y=before[0].Y; break;
                case 2: v.X=before[order[0]].X+rank*dialog.Spacing; break;
                case 3: v.Y=before[order[0]].Y+rank*dialog.Spacing; break;
                case 4:
                    v.Rotation=((v.Rotation+(float)(rng.NextDouble()*2-1)*dialog.RotationRange)%360+360)%360;
                    v.Scale=Math.Clamp(v.Scale*(1+(float)(rng.NextDouble()*2-1)*dialog.ScaleRange/100),.1f,10f); break;
            }
            if (!float.IsFinite(v.X) || !float.IsFinite(v.Y) || v.X<0 || v.Y<0 || v.X>_map.WorldWidth || v.Y>_map.WorldHeight)
            { Say("Group operation rejected: anchor outside map"); return; }
            after[i]=v;
        }
        if (before.TrueForAll(v => float.IsFinite(v.X) && float.IsFinite(v.Y)) && System.Linq.Enumerable.SequenceEqual(before,after)) return;
        void Apply(List<(float X,float Y,float Rotation,float Scale)> values)
        {
            for(int i=0;i<objects.Count;i++) { var o=objects[i]; var v=values[i]; o.X=v.X; o.Y=v.Y; o.Rotation=v.Rotation; o.Scale=v.Scale; }
            _sortedStale=true; _dirtyFile=true;
        }
        Apply(after); _history.Push(()=>Apply(before),()=>Apply(after));
        Say("Group layout updated: " + objects.Count);
    }

    private void Cycle(int d)
    {
        if (_tool == Tool.Tile && _map.TileDefs.Count > 0) _tileIdx = (_tileIdx + d + _map.TileDefs.Count) % _map.TileDefs.Count;
        else if (_tool == Tool.Object && _templateNames.Count > 0) _tplIdx = (_tplIdx + d + _templateNames.Count) % _templateNames.Count;
        else if (_tool == Tool.Spawn) _monsterId = (uint)Math.Clamp((long)_monsterId + d, 1L, (long)uint.MaxValue);
    }

    // ------------------------------------------------------------------ 편집

    private void SetCell(bool block, int idx, int value)
    {
        if (block)
        {
            if (_map.Blocked[idx] == (byte)value) return;
            _map.Blocked[idx] = (byte)value;
            return; // collision overlay reads live data; terrain mesh does not use it
        }
        if (_map.Tiles[idx] == (ushort)value) return;
        _map.Tiles[idx] = (ushort)value;
        _miniDirty = true;
        _chunks?.MarkDirty(idx % _map.Width, idx / _map.Width);
    }

    private void BeginStroke(bool block, int value)
    {
        _stroke = new Dictionary<int, (int, int)>(); _strokeBlock = block; _strokeValue = value;
        _lastBrushCell = null;
        ApplyStroke();
    }

    private void ApplyStroke()
    {
        if (_stroke == null) return;
        (int cx, int cy) = MouseCell();
        if (!_map.InBounds(cx, cy)) { _lastBrushCell = null; return; }
        var previous = _lastBrushCell ?? (cx, cy);
        int x = previous.Item1, y = previous.Item2;
        int dx = Math.Abs(cx - x), dy = -Math.Abs(cy - y);
        int sx = x < cx ? 1 : -1, sy = y < cy ? 1 : -1;
        int error = dx + dy;
        while (true)
        {
            StampBrush(x, y);
            if (x == cx && y == cy) break;
            int twice = 2 * error;
            if (twice >= dy) { error += dy; x += sx; }
            if (twice <= dx) { error += dx; y += sy; }
        }
        _lastBrushCell = (cx, cy);
    }

    private bool TerrainAllows(bool block, int idx) => block || !_terrainMask.HasValue || _map.Tiles[idx] == _terrainMask.Value;

    private void StampBrush(int cx, int cy)
    {
        if (_stroke == null) return;
        int half = _brush / 2;
        for (int dy = 0; dy < _brush; ++dy)
        {
            for (int dx = 0; dx < _brush; ++dx)
            {
                if (!BrushIncludes(dx, dy)) continue;
                int x = cx - half + dx, y = cy - half + dy;
                if (!_map.InBounds(x, y)) continue;
                int idx = y * _map.Width + x;
                if (!TerrainAllows(_strokeBlock, idx)) continue;
                int cur = _strokeBlock ? _map.Blocked[idx] : _map.Tiles[idx];
                int value = _variationStroke ? VariationTile(x, y, _strokeValue) : _strokeValue;
                if (cur == value) continue;
                if (_stroke.TryGetValue(idx, out (int Old, int New) prev)) { if (prev.Old == value) _stroke.Remove(idx); else _stroke[idx] = (prev.Old, value); } else _stroke[idx] = (cur, value);
                SetCell(_strokeBlock, idx, value);
            }
        }
    }

    private bool BrushIncludes(int dx, int dy)
    {
        if (!_roundBrush) return true;
        float r = _brush / 2f, x = dx + 0.5f - r, y = dy + 0.5f - r;
        return x*x + y*y <= r*r;
    }

    private void EndStroke()
    {
        _lastBrushCell = null;
        if (_stroke == null) return;
        Dictionary<int, (int Old, int New)> changes = _stroke; bool block = _strokeBlock; _stroke = null;
        PushChanges(block, changes);
    }

    /// <summary>바뀐 칸(옛 값, 새 값)을 한 번의 되돌리기로 묶어 기록한다.</summary>
    private void PushChanges(bool block, Dictionary<int, (int Old, int New)> changes)
    {
        if (changes.Count == 0) return;
        _history.Push(
            () => { foreach (KeyValuePair<int, (int Old, int New)> kv in changes) SetCell(block, kv.Key, kv.Value.Old); },
            () => { foreach (KeyValuePair<int, (int Old, int New)> kv in changes) SetCell(block, kv.Key, kv.Value.New); }, changes.Count * 48L);
        _dirtyFile = true;
    }

    /// <summary>칸 목록을 value 로 칠한다(이미 같은 값인 칸은 건너뜀). 한 번의 되돌리기.</summary>
    private void CommitCells(bool block, int value, List<int> cells)
    {
        Dictionary<int, (int Old, int New)> changes = new Dictionary<int, (int, int)>();
        foreach (int idx in cells)
        {
            if (!TerrainAllows(block, idx)) continue;
            int cur = block ? _map.Blocked[idx] : _map.Tiles[idx];
            if (cur == value) continue;
            changes[idx] = (cur, value);
            SetCell(block, idx, value);
        }
        PushChanges(block, changes);
    }

    private void StartPaint(bool block, int value, bool useVariation = false)
    {
        (int cx, int cy) = MouseCell();
        if (!_map.InBounds(cx, cy)) return;
        if (_shape == Shape.Brush) { _variationStroke = useVariation && !block && _variationMode != VariationMode.Single; BeginStroke(block, value); return; }
        if (_shape == Shape.Fill) { CommitCells(block, value, TilePaint.Flood(_map, cx, cy, block)); return; }
        _shapeActive = true; _shapeBlock = block; _shapeValue = value; _shapeX = cx; _shapeY = cy;
    }

    /// <summary>끌고 있는 도형(시작 칸 -> 지금 칸)이 덮는 칸.</summary>
    private List<int> ShapeCells()
    {
        (int cx, int cy) = MouseCell();
        switch (_shape)
        {
            case Shape.Line: return TilePaint.Line(_map, _shapeX, _shapeY, cx, cy, _brush);
            case Shape.Rect: return TilePaint.Rect(_map, _shapeX, _shapeY, cx, cy, false);
            case Shape.RectFill: return TilePaint.Rect(_map, _shapeX, _shapeY, cx, cy, true);
            case Shape.Ellipse: return TilePaint.Ellipse(_map, _shapeX, _shapeY, cx, cy, false);
            case Shape.EllipseFill: return TilePaint.Ellipse(_map, _shapeX, _shapeY, cx, cy, true);
            default: return new List<int>();
        }
    }

    private void EndShape()
    {
        if (!_shapeActive) return;
        _shapeActive = false;
        CommitCells(_shapeBlock, _shapeValue, ShapeCells());
    }

    private void PlaceObject()
    {
        if (CurrentTemplate() == null) return;
        (float x, float y) = MouseWorld();
        if (x < 0 || y < 0 || x > _map.WorldWidth || y > _map.WorldHeight) return;
        MapObject o = new MapObject { Template = _templateNames[_tplIdx], X = x, Y = y, Rotation = _ghostRot, Flip = KeyboardState.IsKeyDown(Keys.LeftShift) };
        if (_map.Objects.Exists(a => a.Template == o.Template && Math.Abs(a.X-o.X)<0.01f && Math.Abs(a.Y-o.Y)<0.01f)) { Say("Duplicate anchor: placement skipped"); return; }
        _map.Objects.Add(o); _sortedStale = true; _dirtyFile = true;
        _history.Push(() => { _map.Objects.Remove(o); _sortedStale = true; }, () => { _map.Objects.Add(o); _sortedStale = true; });
    }

    /// <summary>회전을 포함한 그림 상자(축 평행).</summary>
    private bool ObjectBounds(MapObject o, out float x0, out float y0, out float w, out float h)
    {
        w = h = 0;
        bool ok = ObjectVisual.Bounds(_map, o, _showLandscape, out x0, out y0, out float x1, out float y1);
        if (ok) { w = x1 - x0; h = y1 - y0; }
        return ok;
    }

    /// <summary>화면 앞쪽(Y 가 큰) 순으로 커서 아래의 오브젝트를 고른다.</summary>
    private MapObject? PickObject(float wx, float wy, out int index)
    {
        MapObject? best = null; index = -1;
        for (int i = 0; i < _map.Objects.Count; ++i)
        {
            MapObject o = _map.Objects[i];
            if (!ObjectBounds(o, out float x0, out float y0, out float w, out float h)) continue;
            if (wx < x0 || wx > x0 + w || wy < y0 || wy > y0 + h) continue;
            if (best == null || o.Y >= best.Y) { best = o; index = i; }
        }
        return best;
    }

    private void DeleteObject()
    {
        _cam.ScreenToWorld(MouseState.Position.X, MouseState.Position.Y, out float wx, out float wy);
        MapObject? best = PickObject(wx, wy, out int bestIdx);
        if (best == null) return;
        MapObject victim = best; int at = bestIdx;
        _map.Objects.RemoveAt(at); _selection.Remove(victim); _sortedStale = true; _dirtyFile = true;
        _history.Push(() => { _map.Objects.Insert(Math.Min(at, _map.Objects.Count), victim); _sortedStale = true; }, () => { _map.Objects.Remove(victim); _sortedStale = true; });
    }

    // ------------------------------------------------------------------ 선택/이동/회전/크기/복제

    private (float X, float Y) MouseWorldRaw()
    {
        _cam.ScreenToWorld(MouseState.Position.X, MouseState.Position.Y, out float wx, out float wy);
        return (wx, wy);
    }

    private void SelectDown()
    {
        (float wx, float wy) = MouseWorldRaw();
        MapObject? hit = PickObject(wx, wy, out _);
        bool add = KeyboardState.IsKeyDown(Keys.LeftShift);
        if (hit != null)
        {
            if (!_selection.Contains(hit)) { if (!add) _selection.Clear(); _selection.Add(hit); }
            else if (add) { _selection.Remove(hit); return; }
            _dragOrigin = new Dictionary<MapObject, (float, float)>();
            foreach (MapObject o in _selection) _dragOrigin[o] = (o.X, o.Y);
            _dragStartX = wx; _dragStartY = wy;
        }
        else
        {
            if (!add) _selection.Clear();
            _marquee = true; _marqueeAdd = add; _marqueeX = wx; _marqueeY = wy;
        }
    }

    private void DragSelection()
    {
        if (_dragOrigin == null) return;
        (float wx, float wy) = MouseWorldRaw();
        float dx = wx - _dragStartX, dy = wy - _dragStartY;
        if (_snap) { float h = _map.TileSize * 0.5f; dx = MathF.Round(dx / h) * h; dy = MathF.Round(dy / h) * h; }
        foreach (KeyValuePair<MapObject, (float X, float Y)> kv in _dragOrigin) { kv.Key.X = kv.Value.X + dx; kv.Key.Y = kv.Value.Y + dy; }
        _sortedStale = true;
    }

    private void SelectUp()
    {
        if (_dragOrigin != null)
        {
            Dictionary<MapObject, (float X, float Y)> before = _dragOrigin; _dragOrigin = null;
            Dictionary<MapObject, (float X, float Y)> after = new Dictionary<MapObject, (float, float)>();
            bool moved = false;
            foreach (KeyValuePair<MapObject, (float X, float Y)> kv in before) { after[kv.Key] = (kv.Key.X, kv.Key.Y); moved |= kv.Key.X != kv.Value.X || kv.Key.Y != kv.Value.Y; }
            if (moved)
            {
                _dirtyFile = true;
                _history.Push(() => { foreach (KeyValuePair<MapObject, (float X, float Y)> kv in before) { kv.Key.X = kv.Value.X; kv.Key.Y = kv.Value.Y; } _sortedStale = true; },
                              () => { foreach (KeyValuePair<MapObject, (float X, float Y)> kv in after) { kv.Key.X = kv.Value.X; kv.Key.Y = kv.Value.Y; } _sortedStale = true; });
            }
        }
        if (_marquee)
        {
            _marquee = false;
            (float wx, float wy) = MouseWorldRaw();
            float x0 = Math.Min(_marqueeX, wx), x1 = Math.Max(_marqueeX, wx), y0 = Math.Min(_marqueeY, wy), y1 = Math.Max(_marqueeY, wy);
            if (x1 - x0 < 2f / _cam.Zoom && y1 - y0 < 2f / _cam.Zoom) return;       // 클릭만 한 것은 선택 해제로 이미 처리됨
            foreach (MapObject o in _map.Objects)
                if (o.X >= x0 && o.X <= x1 && o.Y >= y0 && o.Y <= y1 && !_selection.Contains(o)) _selection.Add(o);
        }
    }

    /// <summary>선택한 오브젝트의 값을 한꺼번에 바꾸고 한 번의 되돌리기로 묶는다.</summary>
    private void ChangeSelection(Func<MapObject, (float Rot, float Scale)> next)
    {
        if (!AllowLayer(Tool.Object) || Editing || _selection.Count == 0) return;
        // Undo delegates must not retain deleted objects, and no-op edits must
        // not create revisions or incorrectly mark a saved map as modified.
        var live = new HashSet<MapObject>(_map.Objects);
        _selection.RemoveAll(o => !live.Contains(o));
        var changes = new List<(MapObject O, float Rot0, float Scale0, float Rot1, float Scale1)>();
        foreach (MapObject o in _selection)
        {
            (float rotation, float scale) = next(o);
            if (!float.IsFinite(rotation) || !float.IsFinite(scale) || scale <= 0f)
            {
                Say("Invalid object transform");
                return;
            }
            if (o.Rotation != rotation || o.Scale != scale)
                changes.Add((o, o.Rotation, o.Scale, rotation, scale));
        }
        if (changes.Count == 0) return;
        void Apply(bool redo)
        {
            foreach (var c in changes)
            {
                c.O.Rotation = redo ? c.Rot1 : c.Rot0;
                c.O.Scale = redo ? c.Scale1 : c.Scale0;
            }
            _sortedStale = true;
            _dirtyFile = true;
        }
        Apply(true);
        _history.Push(() => Apply(false), () => Apply(true), changes.Count * 40L);
    }

    private void Rotate(float degrees)
    {
        if (_selection.Count == 0) { _ghostRot = ((_ghostRot + degrees) % 360f + 360f) % 360f; return; }       // 선택이 없으면 놓을 오브젝트를 돌린다
        ChangeSelection(o => ((((o.Rotation + degrees) % 360f) + 360f) % 360f, o.Scale));
    }

    private void ScaleSelection(float factor)
    {
        ChangeSelection(o => (o.Rotation, Math.Clamp(o.Scale * factor, 0.1f, 10f)));
    }

    private void DeleteSelection()
    {
        if (!AllowLayer(Tool.Object)) return;
        if (_selection.Count == 0) return;
        List<(MapObject O, int Index)> removed = new List<(MapObject, int)>();
        foreach (MapObject o in _selection) { int i = _map.Objects.IndexOf(o); if (i >= 0) removed.Add((o, i)); }
        removed.Sort((a, b) => a.Index.CompareTo(b.Index));
        for (int k = removed.Count - 1; k >= 0; --k) _map.Objects.RemoveAt(removed[k].Index);
        _selection.Clear(); _sortedStale = true; _dirtyFile = true;
        _history.Push(() => { foreach ((MapObject O, int Index) r in removed) _map.Objects.Insert(Math.Min(r.Index, _map.Objects.Count), r.O); _sortedStale = true; },
                      () => { foreach ((MapObject O, int Index) r in removed) _map.Objects.Remove(r.O); _sortedStale = true; });
    }

    private void Duplicate()
    {
        if (!AllowLayer(Tool.Object)) return;
        if (_selection.Count == 0) return;
        List<MapObject> copies = new List<MapObject>();
        foreach (MapObject o in _selection) copies.Add(new MapObject { Template = o.Template, X = o.X + _map.TileSize, Y = o.Y + _map.TileSize, Scale = o.Scale, Rotation = o.Rotation, Flip = o.Flip });
        if (copies.Exists(o => o.X < 0 || o.Y < 0 || o.X > _map.WorldWidth || o.Y > _map.WorldHeight)) { Say("Duplicate rejected: anchor outside map"); return; }
        _map.Objects.AddRange(copies);
        _selection.Clear(); _selection.AddRange(copies);
        _sortedStale = true; _dirtyFile = true;
        _history.Push(() => { foreach (MapObject c in copies) _map.Objects.Remove(c); _sortedStale = true; }, () => { _map.Objects.AddRange(copies); _sortedStale = true; });
    }

    // ------------------------------------------------------------------ 숲 채우기 / 지우기

    private void ForestDown(bool erase)
    {
        (float wx, float wy) = MouseWorldRaw();
        _forestDrag = true; _forestErase = erase; _forestX = wx; _forestY = wy;
    }

    private void ForestUp()
    {
        if (!_forestDrag) return;
        _forestDrag = false;
        (float wx, float wy) = MouseWorldRaw();
        float x0 = Math.Min(_forestX, wx), x1 = Math.Max(_forestX, wx), y0 = Math.Min(_forestY, wy), y1 = Math.Max(_forestY, wy);
        if (x1 - x0 < 1f || y1 - y0 < 1f) return;
        if (_forestErase)
        {
            List<(MapObject O, int Index)> removed = new List<(MapObject, int)>();
            for (int i = 0; i < _map.Objects.Count; ++i) { MapObject o = _map.Objects[i]; if ((_eraseAllObjects || (CurrentTemplate() != null && o.Template == _templateNames[_tplIdx])) && o.X >= x0 && o.X <= x1 && o.Y >= y0 && o.Y <= y1) removed.Add((o, i)); }
            if (removed.Count == 0) { Say("No matching objects in eraser area"); return; }
            if (_eraseAllObjects && System.Windows.Forms.MessageBox.Show($"Remove all {removed.Count} objects in this area?", "Forest eraser", System.Windows.Forms.MessageBoxButtons.YesNo, System.Windows.Forms.MessageBoxIcon.Warning, System.Windows.Forms.MessageBoxDefaultButton.Button2) != System.Windows.Forms.DialogResult.Yes) return;
            for (int k = removed.Count - 1; k >= 0; --k) _map.Objects.RemoveAt(removed[k].Index);
            foreach ((MapObject O, int Index) r in removed) _selection.Remove(r.O);
            _sortedStale = true; _dirtyFile = true;
            _history.Push(() => { foreach ((MapObject O, int Index) r in removed) _map.Objects.Insert(Math.Min(r.Index, _map.Objects.Count), r.O); _sortedStale = true; },
                          () => { foreach ((MapObject O, int Index) r in removed) _map.Objects.Remove(r.O); _sortedStale = true; });
            Say("removed " + removed.Count + " objects");
            return;
        }
        if (ForestFill.Candidates(_map).Count == 0) { Say("no template has a ScatterWeight; set one in the map file's Templates"); return; }
        List<MapObject> added = ForestFill.Fill(_map, new FillRules { MinX = x0, MinY = y0, MaxX = x1, MaxY = y1, Density = _forestDensity, Seed = _forestSeed++ });
        // Candidate filtering is performed before mutating the map; undo/redo remains atomic.
        if (_forestBambooOnly)
        {
            added = added.Where(o => o.Template != null &&
                (o.Template.Contains("bamboo", StringComparison.OrdinalIgnoreCase) ||
                 o.Template.Contains("대나무", StringComparison.OrdinalIgnoreCase))).ToList();
        }
        float objectClearance = (float)_forestExistingClearance;
        float spawnClearance = (float)_forestSpawnClearance;
        if (objectClearance > 0 || spawnClearance > 0)
        {
            // Index existing objects once rather than scanning the entire map for every candidate.
            // The bucket width equals the search radius, so only adjacent buckets are relevant.
            Dictionary<(long X, long Y), List<MapObject>>? objectBuckets = null;
            if (objectClearance > 0)
            {
                objectBuckets = new Dictionary<(long, long), List<MapObject>>();
                foreach (MapObject existing in _map.Objects)
                {
                    if (!float.IsFinite(existing.X) || !float.IsFinite(existing.Y)) continue;
                    var key = ((long)Math.Floor(existing.X / objectClearance),
                               (long)Math.Floor(existing.Y / objectClearance));
                    if (!objectBuckets.TryGetValue(key, out var bucket))
                        objectBuckets[key] = bucket = new List<MapObject>();
                    bucket.Add(existing);
                }
            }
            // Spawn radii vary, so use a coarse spatial index and expand each query by
            // the largest radius. The exact circle check below preserves prior behavior.
            var spawnBuckets = new Dictionary<(long X, long Y), List<SpawnArea>>();
            double spawnCell = Math.Max(1d, spawnClearance);
            double maxSpawnRadius = 0d;
            if (spawnClearance > 0)
            {
                foreach (var spawn in _map.Spawns)
                {
                    if (!float.IsFinite(spawn.X) || !float.IsFinite(spawn.Y)) continue;
                    maxSpawnRadius = Math.Max(maxSpawnRadius, Math.Max(0d, spawn.Radius));
                    var key = ((long)Math.Floor(spawn.X / spawnCell),
                               (long)Math.Floor(spawn.Y / spawnCell));
                    if (!spawnBuckets.TryGetValue(key, out var bucket))
                        spawnBuckets[key] = bucket = new List<SpawnArea>();
                    bucket.Add(spawn);
                }
            }
            bool ClearOfObjects(MapObject candidate)
            {
                if (objectBuckets == null) return true;
                long cx = (long)Math.Floor(candidate.X / objectClearance);
                long cy = (long)Math.Floor(candidate.Y / objectClearance);
                double radiusSq = (double)objectClearance * objectClearance;
                for (long dx = -1; dx <= 1; dx++)
                    for (long dy = -1; dy <= 1; dy++)
                        if (objectBuckets.TryGetValue((cx + dx, cy + dy), out var bucket))
                            foreach (MapObject existing in bucket)
                            {
                                double x = candidate.X - existing.X, y = candidate.Y - existing.Y;
                                if (x * x + y * y < radiusSq) return false;
                            }
                return true;
            }
            bool ClearOfSpawns(MapObject candidate)
            {
                if (spawnClearance <= 0) return true;
                long cx = (long)Math.Floor(candidate.X / spawnCell);
                long cy = (long)Math.Floor(candidate.Y / spawnCell);
                long range = (long)Math.Ceiling((spawnClearance + maxSpawnRadius) / spawnCell) + 1;
                for (long dx = -range; dx <= range; dx++)
                    for (long dy = -range; dy <= range; dy++)
                        if (spawnBuckets.TryGetValue((cx + dx, cy + dy), out var bucket))
                            foreach (var spawn in bucket)
                            {
                                double x = candidate.X - spawn.X, y = candidate.Y - spawn.Y;
                                double radius = spawnClearance + Math.Max(0d, spawn.Radius);
                                if (x * x + y * y < radius * radius) return false;
                            }
                return true;
            }
            added = added.Where(o => float.IsFinite(o.X) && float.IsFinite(o.Y) &&
                                     ClearOfObjects(o) && ClearOfSpawns(o)).ToList();
        }
        // Keep generated objects separated using a spatial grid (linear expected cost).
        float minimumSpacing = (float)_forestMinimumSpacing;
        if (minimumSpacing > 0f)
        {
            added = added.Where(o => float.IsFinite(o.X) && float.IsFinite(o.Y)).ToList();
            var occupied = new Dictionary<(int X, int Y), List<MapObject>>();
            var separated = new List<MapObject>(added.Count);
            double minSq = (double)minimumSpacing * minimumSpacing;
            foreach (MapObject candidate in added)
            {
                int cx = (int)Math.Floor(candidate.X / minimumSpacing);
                int cy = (int)Math.Floor(candidate.Y / minimumSpacing);
                bool tooClose = false;
                for (int dx = -1; dx <= 1 && !tooClose; dx++)
                    for (int dy = -1; dy <= 1 && !tooClose; dy++)
                        if (occupied.TryGetValue((cx + dx, cy + dy), out var neighbors))
                            tooClose = neighbors.Any(other =>
                                (double)(candidate.X - other.X) * (candidate.X - other.X) +
                                (double)(candidate.Y - other.Y) * (candidate.Y - other.Y) < minSq);
                if (tooClose) continue;
                separated.Add(candidate);
                if (!occupied.TryGetValue((cx, cy), out var cell))
                    occupied[(cx, cy)] = cell = new List<MapObject>();
                cell.Add(candidate);
            }
            added = separated;
        }
        if (added.Count == 0) { Say("숲 배치 후보 없음: 템플릿 필터 또는 보호 거리를 확인하세요"); return; }
        if (added.Count > _forestMaximumObjects)
        {
            Say($"숲 배치 취소: 생성 {added.Count:N0}개가 설정된 최대 {_forestMaximumObjects:N0}개를 초과합니다");
            return;
        }
        if (_forestConfirmBeforeApply && !ConfirmForestPreview(added, x0, y0, x1, y1))
        {
            Say("숲 배치 취소: 지도 변경 없음");
            return;
        }
        _map.Objects.AddRange(added); _sortedStale = true; _dirtyFile = true;
        _history.Push(() => { foreach (MapObject a in added) _map.Objects.Remove(a); _sortedStale = true; }, () => { _map.Objects.AddRange(added); _sortedStale = true; });
        Say("planted " + added.Count + " objects (density " + _forestDensity.ToString("0.0", CultureInfo.InvariantCulture) + ", seed " + (_forestSeed - 1) + ")");
    }

    /// <summary>Shows proposed positions without modifying map state.</summary>
    private bool ConfirmForestPreview(List<MapObject> proposed, float x0, float y0, float x1, float y1)
    {
        using var dialog = new System.Windows.Forms.Form
        {
            Text = "숲 배치 위치 미리보기 (읽기 전용)",
            Width = 760, Height = 620,
            StartPosition = System.Windows.Forms.FormStartPosition.CenterScreen,
            MinimizeBox = false, MaximizeBox = false
        };
        var summary = new System.Windows.Forms.Label
        {
            Dock = System.Windows.Forms.DockStyle.Top, Height = 55,
            Text = $"영역 {x1-x0:0.#} × {y1-y0:0.#}  |  생성 예정 {proposed.Count:N0}개  |  밀도 {_forestDensity:0.##}\n" +
                   "초록색: 배치 후보 / 주황색: 몬스터 스폰 보호 영역 / 회색: 기존 오브젝트",
            TextAlign = System.Drawing.ContentAlignment.MiddleCenter
        };
        var preview = new System.Windows.Forms.Panel
        {
            Dock = System.Windows.Forms.DockStyle.Fill,
            BackColor = System.Drawing.Color.FromArgb(30, 37, 32)
        };
        preview.Paint += (_, e) =>
        {
            var g = e.Graphics;
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            float margin = 18f;
            float width = Math.Max(1f, x1-x0), height = Math.Max(1f, y1-y0);
            float scale = Math.Min((preview.ClientSize.Width-2*margin)/width,
                                   (preview.ClientSize.Height-2*margin)/height);
            if (scale <= 0 || float.IsNaN(scale)) return;
            float ox = (preview.ClientSize.Width-width*scale)/2f;
            float oy = (preview.ClientSize.Height-height*scale)/2f;
            float Px(float x) => ox+(x-x0)*scale;
            float Py(float y) => oy+(y-y0)*scale;
            using var border = new System.Drawing.Pen(System.Drawing.Color.LightGray, 1f);
            using var spawnPen = new System.Drawing.Pen(System.Drawing.Color.Orange, 1.2f);
            using var existingBrush = new System.Drawing.SolidBrush(System.Drawing.Color.Gray);
            using var candidateBrush = new System.Drawing.SolidBrush(System.Drawing.Color.LimeGreen);
            g.DrawRectangle(border, ox, oy, width*scale, height*scale);
            foreach (var spawn in _map.Spawns)
            {
                float r = Math.Max(0f, spawn.Radius)+(float)_forestSpawnClearance;
                if (spawn.X+r<x0 || spawn.X-r>x1 || spawn.Y+r<y0 || spawn.Y-r>y1) continue;
                g.DrawEllipse(spawnPen, Px(spawn.X)-r*scale, Py(spawn.Y)-r*scale,
                              Math.Max(1f,2*r*scale), Math.Max(1f,2*r*scale));
            }
            foreach (var obj in _map.Objects)
            {
                if (obj.X<x0 || obj.X>x1 || obj.Y<y0 || obj.Y>y1) continue;
                g.FillEllipse(existingBrush, Px(obj.X)-2, Py(obj.Y)-2, 4, 4);
            }
            // Rendering is sampled for large sets; all candidates are still applied on confirmation.
            int step = Math.Max(1, proposed.Count/12000);
            for (int i=0; i<proposed.Count; i+=step)
            {
                var obj=proposed[i];
                g.FillEllipse(candidateBrush, Px(obj.X)-2, Py(obj.Y)-2, 4, 4);
            }
        };
        var buttons = new System.Windows.Forms.FlowLayoutPanel
        {
            Dock = System.Windows.Forms.DockStyle.Bottom, Height = 48,
            FlowDirection = System.Windows.Forms.FlowDirection.RightToLeft
        };
        var apply = new System.Windows.Forms.Button { Text = "배치 적용", Width = 110, DialogResult = System.Windows.Forms.DialogResult.OK };
        var cancel = new System.Windows.Forms.Button { Text = "취소", Width = 90, DialogResult = System.Windows.Forms.DialogResult.Cancel };
        buttons.Controls.Add(apply);
        buttons.Controls.Add(cancel);
        dialog.Controls.Add(preview);
        dialog.Controls.Add(summary);
        dialog.Controls.Add(buttons);
        dialog.AcceptButton = apply;
        dialog.CancelButton = cancel;
        return dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK;
    }

    private void PlaceSpawn()
    {
        (float x, float y) = MouseWorld();
        if (x < 0 || y < 0 || x > _map.WorldWidth || y > _map.WorldHeight) return;
        if (_protectSpawnCenter && !SpawnCenterValid(x,y)) { Say("충돌 또는 맵 외부 스폰 배치 금지"); return; }
        SpawnArea s = new SpawnArea { MonsterId = _monsterId, Count = _spawnCount, X = x, Y = y, Radius = _spawnRadius };
        _map.Spawns.Add(s); _dirtyFile = true;
        _history.Push(() => _map.Spawns.Remove(s), () => _map.Spawns.Add(s));
    }

    private void DeleteSpawn()
    {
        _cam.ScreenToWorld(MouseState.Position.X, MouseState.Position.Y, out float wx, out float wy);
        SpawnArea? best = null; int bestIdx = -1; float bestD = float.MaxValue;
        for (int i = 0; i < _map.Spawns.Count; ++i)
        {
            SpawnArea s = _map.Spawns[i];
            float d = MathF.Sqrt((s.X - wx) * (s.X - wx) + (s.Y - wy) * (s.Y - wy));
            if (d <= Math.Max(s.Radius, 3f) && d < bestD) { best = s; bestIdx = i; bestD = d; }
        }
        if (best == null) return;
        SpawnArea victim = best; int at = bestIdx;
        _map.Spawns.RemoveAt(at); _dirtyFile = true;
        _history.Push(() => _map.Spawns.Insert(Math.Min(at, _map.Spawns.Count), victim), () => _map.Spawns.Remove(victim));
    }

    private void Save()
    {
        if (Editing) { Say("Finish the active edit before saving"); return; }
        try {
            MapRecovery.SaveAtomic(_mapPath, _map);
            _history.MarkSaved(); _dirtyFile = false; _backupFailed = false; _backupAt = _clock;
            _backupRevision = -1;
            Say("saved " + _mapPath);
        } catch (Exception ex) { Say("save failed: " + ex.Message); }
    }

    private void BackupRecovery(bool manual)
    {
        // Not every map mutation creates an EditHistory entry. Comparing only
        // history revisions can skip backups of real unsaved map changes.
        // The periodic caller already throttles snapshots to its interval.
        if (Editing || (!manual && !_dirtyFile)) return;
        try {
            MapRecovery.Snapshot(_mapPath, _map);
            _backupRevision = _history.Revision;
            _backupFailed = false;
            _backupAt = _clock;
            Say("Recovery snapshot saved");
        } catch (Exception ex) { _backupFailed = true; _backupAt = _clock; Say("Recovery backup failed: " + ex.Message); }
    }

    /// <summary>기획 원본(GameData/World.xlsx 의 Block, Spawn 시트)에 이 존의 행을 써 넣는다. 이어서 XlsxConverter 로 json 을 다시 만든다.</summary>
    private void ExportXlsx()
    {
        if (!ShowMapAudit(true)) return;
        if (_dataDir == null) { Say("export needs the GameData folder (2nd argument)"); return; }
        string xlsx = System.IO.Path.Combine(_dataDir, "World.xlsx");
        if (!System.IO.File.Exists(xlsx)) { Say("World.xlsx not found in " + _dataDir); return; }
        if (BlockExport.ExportToXlsx(_map, xlsx, out string err)) Say("zone " + _map.ZoneId + " written to World.xlsx (backup World.xlsx.bak). Run XlsxConverter to rebuild Block.json / Spawn.json");
        else Say("xlsx export failed: " + err);
    }

    /// <summary>xlsx 를 거치지 않고 Block.json / Spawn.json 을 바로 고친다(시험용). XlsxConverter 를 다시 돌리면 xlsx 내용으로 덮어쓰인다.</summary>
    private void ExportJson()
    {
        if (!ShowMapAudit(true)) return;
        if (_dataDir == null) { Say("export needs the GameData folder (2nd argument)"); return; }
        if (BlockExport.ExportToDirectory(_map, _dataDir, out string err)) Say("zone " + _map.ZoneId + " written to Block.json / Spawn.json only (not World.xlsx)");
        else Say("json export failed: " + err);
    }

    // ------------------------------------------------------------------ 아틀라스 팔레트

    private const float AtlasPanelW = 340f, AtlasCell = 74f, AtlasGap = 6f, AtlasTop = 60f;

    private void ToggleAtlasPanel()
    {
        if (_atlas == null) { Say("no atlas loaded (put Atlas.json and its image next to the map file)"); return; }
        _atlasPanel = !_atlasPanel;
        if (_atlasNames == null) { _atlasNames = new List<string>(_atlas.File.Sprites.Keys); _atlasNames.Sort(StringComparer.Ordinal); }
    }

    private RectangleLike AtlasPanelRect() { return new RectangleLike(_cam.Width - AtlasPanelW - 12f, AtlasTop, AtlasPanelW, Math.Max(1, ContentBottom - AtlasTop * 2f)); }

    private readonly struct RectangleLike
    {
        public readonly float X, Y, W, H;
        public RectangleLike(float x, float y, float w, float h) { X = x; Y = y; W = w; H = h; }
    }

    private bool InAtlasPanel(float sx, float sy)
    {
        RectangleLike p = AtlasPanelRect();
        return sx >= p.X && sx < p.X + p.W && sy >= p.Y && sy < p.Y + p.H;
    }

    private int AtlasColumns() { return Math.Max(1, (int)((AtlasPanelW - AtlasGap) / (AtlasCell + AtlasGap))); }

    /// <summary>패널 안 i 번째 스프라이트 칸(스크롤 반영).</summary>
    private RectangleLike AtlasCellRect(int i)
    {
        RectangleLike p = AtlasPanelRect();
        int cols = AtlasColumns();
        return new RectangleLike(p.X + AtlasGap + (i % cols) * (AtlasCell + AtlasGap), p.Y + AtlasGap + (i / cols) * (AtlasCell + AtlasGap) - _atlasScroll, AtlasCell, AtlasCell);
    }

    private string? SpriteAt(float sx, float sy)
    {
        if (!_atlasPanel || _atlasNames == null || !InAtlasPanel(sx, sy)) return null;
        for (int i = 0; i < _atlasNames.Count; ++i)
        {
            RectangleLike c = AtlasCellRect(i);
            if (sx >= c.X && sx < c.X + c.W && sy >= c.Y && sy < c.Y + c.H) return _atlasNames[i];
        }
        return null;
    }

    /// <summary>현재 도구가 가리키는 타일 종류/템플릿에 스프라이트를 지정한다(빈 이름이면 해제). 실행 취소로 되돌린다.</summary>
    private void AssignSprite(string name)
    {
        if (!AllowLayer(_tool)) return;
        if (_atlas == null) return;
        AtlasRect? rect = null;
        if (name.Length > 0 && !_atlas.File.Sprites.TryGetValue(name, out rect)) return;

        ObjectTemplate? tpl = null;
        if (_tool == Tool.Object) tpl = CurrentTemplate();
        else if (_tool == Tool.Select && _selection.Count > 0 && _map.Templates.TryGetValue(_selection[0].Template, out ObjectTemplate? sel)) tpl = sel;

        if (_tool == Tool.Tile && CurrentTile() != null)
        {
            TileDef d = CurrentTile()!;
            string oldSprite = d.Sprite; int oldColor = d.Color;
            int avg = rect != null ? SpriteFit.AverageColor(_atlas.Tex.Argb, _atlas.Tex.Width, _atlas.Tex.Height, rect) : -1;
            int newColor = avg >= 0 ? avg : oldColor;
            d.Sprite = name; d.Color = newColor;
            _miniDirty = true; _chunks?.MarkAllDirty(); _dirtyFile = true;
            _history.Push(() => { d.Sprite = oldSprite; d.Color = oldColor; _miniDirty = true; _chunks?.MarkAllDirty(); }, () => { d.Sprite = name; d.Color = newColor; _miniDirty = true; _chunks?.MarkAllDirty(); });
            Say("tile " + d.Name + (name.Length > 0 ? " sprite = " + name : " sprite cleared") + (avg >= 0 ? " (colour set to the sprite's average)" : ""));
        }
        else if (tpl != null)
        {
            ObjectTemplate t = tpl;
            string oldSprite = t.Sprite; float oldWidth = t.Width;
            float newWidth = rect != null ? SpriteFit.WidthForHeight(rect, t.Height, t.Width) : oldWidth;
            t.Sprite = name; t.Width = newWidth;
            _sortedStale = true; _dirtyFile = true;
            _history.Push(() => { t.Sprite = oldSprite; t.Width = oldWidth; _sortedStale = true; }, () => { t.Sprite = name; t.Width = newWidth; _sortedStale = true; });
            Say("template " + t.Name + (name.Length > 0 ? " sprite = " + name + " (width " + newWidth.ToString("0.##", CultureInfo.InvariantCulture) + " at height " + t.Height.ToString("0.##", CultureInfo.InvariantCulture) + ")" : " sprite cleared"));
        }
        else Say("pick the tile tool (1) with a tile, or the object tool (3) with a template, before assigning a sprite");
    }

    private void DrawAtlasPanel(Batch b)
    {
        if (!_atlasPanel || _atlas == null || _atlasNames == null) return;
        RectangleLike p = AtlasPanelRect();
        b.Texture(0);
        b.Rect(p.X, p.Y, p.W, p.H, new Color4(0.05f, 0.06f, 0.08f, 0.92f));
        b.RectOutline(p.X, p.Y, p.W, p.H, 2f, new Color4(1f, 1f, 1f, 0.35f));
        string current = "";
        if (_tool == Tool.Tile && CurrentTile() != null) current = CurrentTile()!.Sprite;
        else if (_tool == Tool.Object && CurrentTemplate() != null) current = CurrentTemplate()!.Sprite;
        else if (_tool == Tool.Select && _selection.Count > 0 && _map.Templates.TryGetValue(_selection[0].Template, out ObjectTemplate? st)) current = st.Sprite;

        int cols = AtlasColumns();
        int rows = (_atlasNames.Count + cols - 1) / cols;
        float content = rows * (AtlasCell + AtlasGap) + AtlasGap;
        _atlasScroll = Math.Clamp(_atlasScroll, 0f, Math.Max(0f, content - p.H));
        for (int i = 0; i < _atlasNames.Count; ++i)
        {
            RectangleLike c = AtlasCellRect(i);
            if (c.Y + c.H < p.Y || c.Y > p.Y + p.H) continue;                    // 패널 밖(스크롤)은 건너뛴다
            if (c.Y < p.Y || c.Y + c.H > p.Y + p.H) continue;                    // 걸친 칸은 그리지 않는다(자르기 없이 깔끔하게)
            string name = _atlasNames[i];
            b.Texture(0);
            b.Rect(c.X, c.Y, c.W, c.H, new Color4(0.16f, 0.17f, 0.2f, 1f));
            AtlasRect r = _atlas.File.Sprites[name];
            float s = Math.Min((c.W - 6f) / r.W, (c.H - 6f) / r.H);
            float w = r.W * s, h = r.H * s;
            if (_atlas.TryGetUv(name, out float u0, out float v0, out float u1, out float v1))
            {
                b.Texture(_atlas.Tex.Id);
                b.Sprite(c.X + (c.W - w) * 0.5f, c.Y + (c.H - h) * 0.5f, w, h, u0, v0, u1, v1, Color4.White);
                b.Texture(0);
            }
            bool sel = name == current, hover = name == _hoverSprite;
            b.RectOutline(c.X - 1f, c.Y - 1f, c.W + 2f, c.H + 2f, sel ? 3f : 1f, sel ? new Color4(1f, 0.9f, 0.2f, 1f) : hover ? new Color4(0.4f, 0.9f, 1f, 1f) : new Color4(1f, 1f, 1f, 0.25f));
        }
    }

    // ------------------------------------------------------------------ 갱신

    protected override void OnUpdateFrame(FrameEventArgs args)
    {
        base.OnUpdateFrame(args);
        _clock += args.Time;
        if (_layoutDrag != 0) { if(IsFocused && MouseState.IsButtonDown(MouseButton.Left)) ResizeLayout(); else { _layoutDrag=0; SaveEditorLayout(); } return; }
        if (_editorMenu?.Dispatch() == true) return;
        if (!Editing && _clock - _backupAt >= (_backupFailed ? 10 : 60)) { _backupAt = _clock; BackupRecovery(false); }
        if (!IsFocused)
        {
            _miniDrag=false;
            EndStroke();
            _marquee = _shapeActive = _forestDrag = false;
            if (_dragOrigin != null) SelectUp();
            _panning = false; _panButton = null; _editButton = null;
            return;
        }

        if (_miniDrag) { if(MiniActive && MouseState.IsButtonDown(MouseButton.Left)) { MiniNavigate(); return; } _miniDrag=false; }
        if (_panning && (_panButton is not MouseButton pan || !MouseState.IsButtonDown(pan))) { _panning = false; _panButton = null; }
        if (Editing && (_editButton is not MouseButton active || !MouseState.IsButtonDown(active)))
        {
            // A missed release must not leave a live gesture or apply an unknown endpoint.
            CancelGesture();
            return;
        }
        if (_panning) { _cam.X -= MouseState.Delta.X / _cam.Zoom; _cam.Y -= MouseState.Delta.Y / _cam.Zoom; }
        if (!Editing && !_panning && !KeyboardState.IsKeyDown(Keys.LeftAlt) && !KeyboardState.IsKeyDown(Keys.RightAlt) && !KeyboardState.IsKeyDown(Keys.LeftControl) && !KeyboardState.IsKeyDown(Keys.RightControl))
        {
            float v = 700f / _cam.Zoom * (float)args.Time * (KeyboardState.IsKeyDown(Keys.LeftShift) ? 2.5f : 1f);
            if (KeyboardState.IsKeyDown(Keys.A) || KeyboardState.IsKeyDown(Keys.Left)) _cam.X -= v;
            if (KeyboardState.IsKeyDown(Keys.D) || KeyboardState.IsKeyDown(Keys.Right)) _cam.X += v;
            if (KeyboardState.IsKeyDown(Keys.W) || KeyboardState.IsKeyDown(Keys.Up)) _cam.Y -= v;
            if (KeyboardState.IsKeyDown(Keys.S) || KeyboardState.IsKeyDown(Keys.Down)) _cam.Y += v;
        }
        if (_stroke != null && _editButton is MouseButton button && MouseState.IsButtonDown(button))
        {
            if (OverPanel()) _lastBrushCell = null;
            else ApplyStroke();
        }
        if (_dragOrigin != null && !OverPanel()) DragSelection();
        _hoverSprite = _atlasPanel ? (SpriteAt(MouseState.Position.X, MouseState.Position.Y) ?? "") : "";

        if (_clock - _titleAt > 0.15) { _titleAt = _clock; UpdateTitle(); }
    }

    private double fpsTime, fps, renderMs;
    private int visibleObjects, visibleSpawns;
    private int fpsFrames;
    private void UpdateTitle()
    {
        (int cx, int cy) = MouseCell();
        string what = _tool switch
        {
            Tool.Tile => "tile " + (CurrentTile()?.Name ?? "-") + " brush " + _brush + " shape " + _shape + " (T) mask=" + (_terrainMask?.ToString() ?? "off") + " (M)",
            Tool.Block => "block brush " + _brush + " shape " + _shape + " (T) (LMB block, RMB clear)",
            Tool.Object => "object " + (_templateNames.Count > 0 ? _templateNames[_tplIdx] : "-") + " rot " + _ghostRot.ToString("0", CultureInfo.InvariantCulture),
            Tool.Select => "select " + _selection.Count + " (drag move, R rotate, ,/. scale, Del, Ctrl+D copy)",
            Tool.Forest => "forest density " + _forestDensity.ToString("0.0", CultureInfo.InvariantCulture) + " (LMB drag plant, RMB drag clear)",
            _ => "spawn monster " + _monsterId + " x" + _spawnCount + " r" + _spawnRadius.ToString("0", CultureInfo.InvariantCulture),
        };
        var (wx, wy) = MouseWorldRaw();
        string location = _map.InBounds(cx, cy) ? $"cell {cx},{cy} | chunk {cx / ChunkRenderer.Size},{cy / ChunkRenderer.Size}" : "outside map";
        string s = (_dirtyFile || Editing ? "* " : "") + "MapEditor - zone " + _map.ZoneId + " " + _map.Width + "x" + _map.Height + " | " + _tool + ": " + what
            + $" | {location} | world {wx:F1},{wy:F1} | zoom " + _cam.Zoom.ToString("0.00", CultureInfo.InvariantCulture)
            + " | objects " + _map.Objects.Count + " spawns " + _map.Spawns.Count + (_snap ? " | snap" : "") + (_dirtyFile || Editing ? " | *modified*" : " | saved");
        if (_tool==Tool.Object || _tool==Tool.Tile) s += " | palette page " + (_palettePage+1) + " (wheel)";
        s += $" | G:{_showGrid} B:{_showCollision} O:{_showObjects} F9:{_showSpawns} F10:{_showChunkGrid} | Tab Workspace | F1 Help";
        s += " | Undo " + _history.UndoCount + " / Redo " + _history.RedoCount;
        if (_atlasPanel && _hoverSprite.Length > 0) s += " | sprite " + _hoverSprite;
        if (_clock < _msgUntil) s += " | " + _msg;
        s += $" | FPS {fps:F0} | CPU submit {renderMs:F1} ms | Visible {visibleObjects} objects / {visibleSpawns} spawns | Rebuilt {_chunks?.RebuiltChunks ?? 0} | Tiles {_chunks?.VisibleChunks ?? 0}/{_chunks?.CachedChunks ?? 0} | GPU cache {((_chunks?.CachedBytes ?? 0)+(_landscape?.CachedBytes ?? 0))/1048576.0:F1} MiB";
        if (StatusActive) { Title = (_dirtyFile || Editing ? "* " : "") + $"MapEditor - Zone {_map.ZoneId} | {_tool}"; return; }
        Title = ((ToolbarHover() ?? LeftPaletteHover()) is string tip ? tip + " | " : "") + s + " | Light: " + LightNames[_lightMode] + (_landscape == null ? "" : $" | Landscape {(_showLandscape ? "ON" : "OFF")} {_landscape.ReadyCount}/{_landscape.TotalCount}, errors {_landscape.FailedCount}");
    }

    // ------------------------------------------------------------------ 그리기

    private static Color4 Hash(string s, float a)
    {
        uint h = 2166136261u; foreach (char c in s) h = (h ^ c) * 16777619u;
        return new Color4(0.35f + (h & 255) / 255f * 0.5f, 0.35f + ((h >> 8) & 255) / 255f * 0.5f, 0.35f + ((h >> 16) & 255) / 255f * 0.5f, a);
    }

    private void RebuildSorted()
    {
        _sorted.Clear(); _sorted.AddRange(_map.Objects);
        _sorted.Sort((a, b) => { int c = a.Y.CompareTo(b.Y); return c != 0 ? c : a.X.CompareTo(b.X); });
        _sortedStale = false;
    }

    private void DrawObject(Batch b, MapObject o, float alpha)
    {
        if (!_map.Templates.TryGetValue(o.Template, out ObjectTemplate? t)) return;
        ObjectVisual.Size(_map,t,o,_showLandscape,out float w,out float h);
        Span<float> cx = stackalloc float[4], cy = stackalloc float[4];
        for (int i = 0; i < 4; ++i) ObjectVisual.Corner(t,o,w,h,i ^ (i >> 1),out cx[i],out cy[i]);
        float u0, v0, u1, v1;
        if (_atlas != null && t.Sprite.Length > 0 && _atlas.TryGetUv(t.Sprite, out u0, out v0, out u1, out v1))
        {
            if (o.Flip) { float tmp = u0; u0 = u1; u1 = tmp; }
            b.Texture(_atlas.Tex.Id);
            b.Quad(cx[0], cy[0], cx[1], cy[1], cx[2], cy[2], cx[3], cy[3], u0, v0, u1, v1, new Color4(1f, 1f, 1f, alpha));
        }
        else
        {
            b.Texture(0);
            b.Quad(cx[0], cy[0], cx[1], cy[1], cx[2], cy[2], cx[3], cy[3], -1f, -1f, -1f, -1f, Hash(o.Template, 0.75f * alpha));
            Color4 oc = new Color4(0f, 0f, 0f, 0.6f * alpha); float th = 1f / _cam.Zoom;
            for (int i = 0; i < 4; ++i) b.Line(cx[i], cy[i], cx[(i + 1) % 4], cy[(i + 1) % 4], th, oc);
        }
    }

    /// <summary>내보내는 충돌과 똑같은 모양(회전/배율 적용)을 그린다.</summary>
    private void DrawColliders(Batch b, MapObject o, Color4 c, bool cull = false)
    {
        if (!_map.Templates.TryGetValue(o.Template, out ObjectTemplate? t)) return;
        float th = 1.5f / _cam.Zoom;
        _cam.Bounds(out float left, out float top, out float right, out float bottom);
        DrawCollidersVisible(b, o, t, c, cull, th, left, top, right, bottom);
    }

    // Avoid querying the camera bounds for every object in a large collision overlay.
    private static void DrawCollidersVisible(Batch b, MapObject o, ObjectTemplate t, Color4 c,
        bool cull, float th, float left, float top, float right, float bottom)
    {
        foreach (Collider col in t.Colliders)
        {
            BlockOut p = ColliderMath.Place(col, o);
            if (cull && p.Type == Collider.Circle) {
                double r = Math.Abs(p.R) + th;
                if (p.X+r < left || p.X-r > right || p.Y+r < top || p.Y-r > bottom) continue;
            }
            if (cull && p.Type != Collider.Circle)
            {
                double x2 = p.X + p.W, y2 = p.Y + p.H;
                if (Math.Max(p.X,x2)+th < left || Math.Min(p.X,x2)-th > right ||
                    Math.Max(p.Y,y2)+th < top || Math.Min(p.Y,y2)-th > bottom) continue;
            }
            if (p.Type == Collider.Circle) b.CircleOutline((float)p.X, (float)p.Y, (float)p.R, 24, th, c);
            else b.RectOutline((float)p.X, (float)p.Y, (float)p.W, (float)p.H, th, c);
        }
    }

    protected override void OnRenderFrame(FrameEventArgs args)
    {
        base.OnRenderFrame(args);
        fpsTime += args.Time; fpsFrames++; if(fpsTime>=0.5) { fps=fpsFrames/fpsTime; fpsTime=0; fpsFrames=0; }
        if (_shader == null || _batch == null || _chunks == null) return;
        long renderStart = System.Diagnostics.Stopwatch.GetTimestamp();
        visibleObjects = visibleSpawns = 0;
        Batch b = _batch;
        GL.ClearColor(0.09f, 0.10f, 0.12f, 1f);
        GL.Clear(ClearBufferMask.ColorBufferBit);

        _shader.SetWorldView(_cam);
        _shader.SetLighting(_showLandscape ? _lightMode : 0);
        if (_showTerrain) _chunks.Draw(_map, _atlas, _cam);
        if (_showLandscape) _landscape?.Draw(b, _cam);
        float px = 1f / _cam.Zoom;
        float tilePx = _map.TileSize * _cam.Zoom;
        _cam.Bounds(out float minX, out float minY, out float maxX, out float maxY);

        b.Flush();
        _shader.SetLighting(0);
        b.Texture(0);
        b.RectOutline(0, 0, _map.WorldWidth, _map.WorldHeight, 2f * px, new Color4(1f, 1f, 1f, 0.7f));

        if (_showGrid && tilePx >= 14f)
        {
            Color4 gc = new Color4(0f, 0f, 0f, 0.18f);
            int gx0 = Math.Max(0, (int)MathF.Floor(minX / _map.TileSize)), gx1 = Math.Min(_map.Width, (int)MathF.Ceiling(maxX / _map.TileSize));
            int gy0 = Math.Max(0, (int)MathF.Floor(minY / _map.TileSize)), gy1 = Math.Min(_map.Height, (int)MathF.Ceiling(maxY / _map.TileSize));
            for (int x = gx0; x <= gx1; ++x) b.Rect(x * _map.TileSize - px * 0.5f, gy0 * _map.TileSize, px, (gy1 - gy0) * _map.TileSize, gc);
            for (int y = gy0; y <= gy1; ++y) b.Rect(gx0 * _map.TileSize, y * _map.TileSize - px * 0.5f, (gx1 - gx0) * _map.TileSize, px, gc);
        }

        if (_showChunkGrid)
        {
            float step = ChunkRenderer.Size * _map.TileSize;
            if (step * _cam.Zoom >= 8f)
            {
                Color4 cc = new Color4(0.2f, 0.8f, 1f, 0.65f);
                for (float x = Math.Max(0, MathF.Ceiling(minX / step) * step); x <= Math.Min(maxX, _map.WorldWidth); x += step)
                    b.Line(x, Math.Max(0f, minY), x, Math.Min(_map.WorldHeight, maxY), px, cc);
                for (float y = Math.Max(0, MathF.Ceiling(minY / step) * step); y <= Math.Min(maxY, _map.WorldHeight); y += step)
                    b.Line(Math.Max(0f, minX), y, Math.Min(_map.WorldWidth, maxX), y, px, cc);
            }
        }
        if (_selectedChunk is { } selected)
        {
            float x = selected.X * _map.TileSize, y = selected.Y * _map.TileSize;
            float w = Math.Min(ChunkRenderer.Size, _map.Width-selected.X)*_map.TileSize;
            float h = Math.Min(ChunkRenderer.Size, _map.Height-selected.Y)*_map.TileSize;
            var c = new Color4(1f, 0.85f, 0.2f, 1f);
            b.Line(x,y,x+w,y,px*2,c); b.Line(x+w,y,x+w,y+h,px*2,c);
            b.Line(x+w,y+h,x,y+h,px*2,c); b.Line(x,y+h,x,y,px*2,c);
        }
        b.Flush();
        _shader.SetLighting(_showLandscape ? _lightMode : 0);
        if (_showObjects)
        {
            if (_sortedStale) RebuildSorted();
            if (_showLandscape && _showShadows && _cam.Zoom >= 2f)
                foreach (MapObject o in _sorted)
                    PreviewShadow.Draw(b, _map, o, minX, minY, maxX, maxY);
            foreach (MapObject o in _sorted)
            {
                if (!ObjectBounds(o, out float x0, out float y0, out float w, out float h)) continue;
                if (x0 > maxX || x0 + w < minX || y0 > maxY || y0 + h < minY) continue;
                visibleObjects++;
                DrawObject(b, o, 1f);
            }
        }

        b.Flush();
        _shader.SetLighting(0);
        if (_showCollision)
        {
            b.Texture(0);
            if (tilePx >= 5f)
            {
                Color4 bc = new Color4(0.9f, 0.15f, 0.15f, 0.38f);
                int x0 = Math.Max(0, (int)MathF.Floor(minX / _map.TileSize)), x1 = Math.Min(_map.Width - 1, (int)MathF.Floor(maxX / _map.TileSize));
                int y0 = Math.Max(0, (int)MathF.Floor(minY / _map.TileSize)), y1 = Math.Min(_map.Height - 1, (int)MathF.Floor(maxY / _map.TileSize));
                for (int y = y0; y <= y1; ++y)
                    for (int x = x0; x <= x1; ++x)
                        if (_map.IsCellBlocked(x, y)) b.Rect(x * _map.TileSize, y * _map.TileSize, _map.TileSize, _map.TileSize, bc);
            }
            Color4 cc = new Color4(1f, 0.25f, 0.2f, 0.95f);
            // View bounds are shared by every collider in this frame.
            float colliderThickness = 1.5f * px;
            foreach (MapObject o in _map.Objects)
                if (_map.Templates.TryGetValue(o.Template, out ObjectTemplate? template))
                    DrawCollidersVisible(b, o, template, cc, true, colliderThickness, minX, minY, maxX, maxY);
        }

        Color4 sc = new Color4(0.95f, 0.7f, 0.1f, 0.9f);
        if (_showSpawns) foreach (SpawnArea s in _map.Spawns)
        {
            if (!float.IsFinite(s.X) || !float.IsFinite(s.Y) || !float.IsFinite(s.Radius)) continue;
            Color4 spawnColor = _spawnAuditOverlay && _spawnWarnings.Contains(s) ? new Color4(1f,0.2f,0.2f,0.95f) : sc;
            float radius = Math.Max(s.Radius, Math.Max(0.5f, 4f * px));
            if (s.X + radius < minX || s.X - radius > maxX || s.Y + radius < minY || s.Y - radius > maxY) continue;
            visibleSpawns++;
            b.CircleFill(s.X, s.Y, Math.Max(s.Radius, 0.5f), 32, new Color4(0.95f, 0.7f, 0.1f, 0.16f));
            b.CircleOutline(s.X, s.Y, Math.Max(s.Radius, 0.5f), 32, 1.5f * px, spawnColor);
            b.Rect(s.X - 3 * px, s.Y - 3 * px, 6 * px, 6 * px, spawnColor);
        }

        b.Texture(0);
        foreach (MapObject o in _selection)
        {
            if (!ObjectBounds(o, out float sx0, out float sy0, out float sw, out float sh)) continue;
            if (sx0 > maxX || sx0 + sw < minX || sy0 > maxY || sy0 + sh < minY) continue;
            b.RectOutline(sx0, sy0, sw, sh, 2f * px, new Color4(0.2f, 0.9f, 1f, 0.95f));
            b.Rect(o.X - 3 * px, o.Y - 3 * px, 6 * px, 6 * px, new Color4(0.2f, 0.9f, 1f, 1f));
        }
        if (_marquee)
        {
            (float mx, float my) = MouseWorldRaw();
            float rx = Math.Min(_marqueeX, mx), ry = Math.Min(_marqueeY, my), rw = Math.Abs(mx - _marqueeX), rh = Math.Abs(my - _marqueeY);
            b.Rect(rx, ry, rw, rh, new Color4(0.2f, 0.9f, 1f, 0.12f));
            b.RectOutline(rx, ry, rw, rh, 1.5f * px, new Color4(0.2f, 0.9f, 1f, 0.9f));
        }
        if (_forestDrag)
        {
            (float mx, float my) = MouseWorldRaw();
            float rx = Math.Min(_forestX, mx), ry = Math.Min(_forestY, my), rw = Math.Abs(mx - _forestX), rh = Math.Abs(my - _forestY);
            Color4 fc = _forestErase ? new Color4(1f, 0.3f, 0.25f, 1f) : new Color4(0.3f, 1f, 0.4f, 1f);
            b.Rect(rx, ry, rw, rh, new Color4(fc.R, fc.G, fc.B, 0.14f));
            b.RectOutline(rx, ry, rw, rh, 2f * px, fc);
        }
        if (_auditFocus is { } target)
        {
            float radius = 18f * px;
            var marker = new Color4(1f, 0.85f, 0.1f, 1f);
            b.Texture(0);
            b.RectOutline(target.X - radius, target.Y - radius, radius * 2f, radius * 2f, 2f * px, marker);
            b.Rect(target.X - 28f * px, target.Y - px, 56f * px, 2f * px, marker);
            b.Rect(target.X - px, target.Y - 28f * px, 2f * px, 56f * px, marker);
        }
        if (_diagnostics != null) _diagnostics.Draw(b, _cam);
        else if (IsFocused && !_panning && !OverPanel() && _regionMode == RegionMode.None) DrawCursor(b, px);
        DrawRegion(b, px);
        b.Flush();

        _shader.SetScreenView(_cam.Width, _cam.Height);
        DrawPalette(b);
        DrawAtlasPanel(b);
        DrawInspector(b);
        DrawMini(b);
        DrawToolbar(b);
        DrawStatus(b);
        DrawLayoutGrips(b);
        b.Flush();
        double elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(renderStart).TotalMilliseconds;
        renderMs = renderMs == 0 ? elapsed : renderMs * 0.9 + elapsed * 0.1;
        SwapBuffers();
    }

    private void DrawCursor(Batch b, float px)
    {
        b.Texture(0);
        if (_shapeActive)
        {
            List<int> cells = ShapeCells();
            Color4 pc = _shapeBlock ? new Color4(1f, 0.3f, 0.3f, 0.45f) : new Color4(1f, 1f, 1f, 0.4f);
            int shown = Math.Min(cells.Count, 40000);
            for (int i = 0; i < shown; ++i) if (TerrainAllows(_shapeBlock, cells[i])) b.Rect((cells[i] % _map.Width) * _map.TileSize, (cells[i] / _map.Width) * _map.TileSize, _map.TileSize, _map.TileSize, pc);
            return;
        }
        if (_tool == Tool.Tile || _tool == Tool.Block)
        {
            (int cx, int cy) = MouseCell();
            int half = _brush / 2;
            Color4 c = _tool == Tool.Block ? new Color4(1f, 0.3f, 0.3f, 0.9f) : new Color4(1f, 1f, 1f, 0.9f);
            if (_shape == Shape.Brush)
            {
                for (int dy = 0; dy < _brush; dy++)
                    for (int dx = 0; dx < _brush; dx++)
                        if (BrushIncludes(dx, dy) && _map.InBounds(cx-half+dx, cy-half+dy) && TerrainAllows(_tool == Tool.Block, (cy-half+dy)*_map.Width+cx-half+dx))
                            b.Rect((cx-half+dx)*_map.TileSize, (cy-half+dy)*_map.TileSize, _map.TileSize, _map.TileSize, new Color4(c.R,c.G,c.B,0.25f));
            }
            else b.RectOutline((cx - half) * _map.TileSize, (cy - half) * _map.TileSize, _brush * _map.TileSize, _brush * _map.TileSize, 2f * px, c);
        }
        else if (_tool == Tool.Object && CurrentTemplate() != null)
        {
            (float x, float y) = MouseWorld();
            MapObject ghost = new MapObject { Template = _templateNames[_tplIdx], X = x, Y = y, Rotation = _ghostRot, Flip = KeyboardState.IsKeyDown(Keys.LeftShift) };
            DrawObject(b, ghost, 0.55f);
            b.Texture(0);
            DrawColliders(b, ghost, new Color4(0.3f, 1f, 0.4f, 0.95f));
        }
        else if (_tool == Tool.Spawn)
        {
            (float x, float y) = MouseWorld();
            b.CircleOutline(x, y, _spawnRadius, 32, 2f * px, new Color4(1f, 0.85f, 0.2f, 0.95f));
        }
    }

    private void DrawPalette(Batch b)
    {
        b.Texture(0);
        List<PaletteItem> items = Palette();
        if (LeftPaletteActive) DrawLeftPaletteHeader(b);
        if (items.Count == 0) return;
        float top = float.MaxValue; foreach (PaletteItem p in items) top = Math.Min(top, p.Y);
        if (!LeftPaletteActive) b.Rect(0, top - 10f, _cam.Width, _cam.Height - top + 10f, new Color4(0f, 0f, 0f, 0.5f));
        foreach (PaletteItem p in items)
        {
            bool sel = _tool == Tool.Tile ? p.Index == _tileIdx : p.Index == _tplIdx;
            if (_tool == Tool.Tile)
            {
                TileDef d = _map.TileDefs[p.Index];
                float u0, v0, u1, v1;
                if (_atlas != null && d.Sprite.Length > 0 && _atlas.TryGetUv(d.Sprite, out u0, out v0, out u1, out v1)) { b.Texture(_atlas.Tex.Id); b.Sprite(p.X, p.Y, p.W, p.H, u0, v0, u1, v1, Color4.White); b.Texture(0); }
                else b.Rect(p.X, p.Y, p.W, p.H, new Color4(((d.Color >> 16) & 255) / 255f, ((d.Color >> 8) & 255) / 255f, (d.Color & 255) / 255f, 1f));
                if (LeftPaletteActive && _favoriteTiles.Contains(d.Id)) b.Rect(p.X, p.Y, 8, 8, new Color4(1f,.8f,.2f,1f));
                if (d.Blocked) b.Rect(p.X, p.Y + p.H - 6, p.W, 6, new Color4(0.9f, 0.15f, 0.15f, 0.9f));       // 차단 타일 표시
            }
            else
            {
                string name = _templateNames[p.Index];
                ObjectTemplate t = _map.Templates[name];
                b.Rect(p.X, p.Y, p.W, p.H, new Color4(0.2f, 0.2f, 0.22f, 1f));
                float u0, v0, u1, v1;
                float s = Math.Min((p.W - 8f) / Math.Max(0.01f, t.Width), (p.H - 8f) / Math.Max(0.01f, t.Height));
                float w = t.Width * s, h = t.Height * s, x = p.X + (p.W - w) * 0.5f, y = p.Y + (p.H - h) * 0.5f;
                if (_atlas != null && t.Sprite.Length > 0 && _atlas.TryGetUv(t.Sprite, out u0, out v0, out u1, out v1)) { b.Texture(_atlas.Tex.Id); b.Sprite(x, y, w, h, u0, v0, u1, v1, Color4.White); b.Texture(0); }
                else b.Rect(x, y, w, h, Hash(name, 0.9f));
            }
            b.RectOutline(p.X - 2, p.Y - 2, p.W + 4, p.H + 4, sel ? 3f : 1f, sel ? new Color4(1f, 0.9f, 0.2f, 1f) : new Color4(1f, 1f, 1f, 0.3f));
        }
    }
}
