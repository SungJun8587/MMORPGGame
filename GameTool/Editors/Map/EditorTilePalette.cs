using System;
using System.Collections.Generic;
using System.Windows.Forms;
using OpenTK.Mathematics;

namespace Game.MapEditor;

public sealed partial class EditorWindow
{
    private bool _leftPalette = true;
    private int _tilePage, _tileThumb = 48, _tileFilterMode;
    private string _tileQuery = "";
    private readonly HashSet<int> _favoriteTiles = new();
    private readonly List<int> _recentTiles = new();
    private bool LeftPaletteActive => _leftPalette && _tool == Tool.Tile && _cam.Width >= 480 && ContentBottom >= PaletteTop + 100;
    private int PaletteTop => (_toolbarVisible ? ToolbarBottom : 0) + 4;
    private int LeftPaletteWidth => Math.Min(_layoutLeft, _cam.Width / 3);
    private int TileColumns => Math.Max(1, (LeftPaletteWidth - 12) / (_tileThumb + 6));
    private int TileCapacity => TileColumns * Math.Max(1, (ContentBottom - PaletteTop - 42) / (_tileThumb + 6));
    private bool OverLeftPalette() => LeftPaletteActive && MouseState.Position.X >= 0 && MouseState.Position.X < LeftPaletteWidth && MouseState.Position.Y >= PaletteTop;
    private List<int> FilteredTiles()
    {
        var result = new List<int>();
        for (int i = 0; i < _map.TileDefs.Count; i++) {
            var d = _map.TileDefs[i];
            if (_tileFilterMode == 1 && !_favoriteTiles.Contains(d.Id)) continue;
            if (_tileFilterMode == 2 && !_recentTiles.Contains(d.Id)) continue;
            if (_tileFilterMode == 3 && !d.Blocked || _tileFilterMode == 4 && d.Blocked) continue;
            if (_tileQuery.Length != 0 && !d.Name.Contains(_tileQuery, StringComparison.OrdinalIgnoreCase) && !d.Id.ToString().Contains(_tileQuery)) continue;
            result.Add(i);
        }
        if (_tileFilterMode == 2) result.Sort((a,b) => _recentTiles.IndexOf(_map.TileDefs[a].Id).CompareTo(_recentTiles.IndexOf(_map.TileDefs[b].Id)));
        return result;
    }
    private List<PaletteItem> LeftTiles()
    {
        var ids = FilteredTiles(); var items = new List<PaletteItem>();
        _tilePage = Math.Clamp(_tilePage, 0, Math.Max(0, (ids.Count - 1) / TileCapacity));
        int start = _tilePage * TileCapacity;
        for (int i = start; i < Math.Min(ids.Count, start + TileCapacity); i++) {
            int j = i - start;
            items.Add(new PaletteItem { X = 6 + j % TileColumns * (_tileThumb + 6), Y = PaletteTop + 38 + j / TileColumns * (_tileThumb + 6), W = _tileThumb, H = _tileThumb, Index = ids[i] });
        }
        return items;
    }
    private void RememberTile(int index)
    {
        if (index < 0 || index >= _map.TileDefs.Count) return;
        int id = _map.TileDefs[index].Id; _recentTiles.Remove(id); _recentTiles.Insert(0,id);
        if (_recentTiles.Count > 40) _recentTiles.RemoveAt(40);
    }
    private int LeftHeaderHit() => MouseState.Position.Y < PaletteTop + 32 ? Math.Clamp((int)MouseState.Position.X * 4 / LeftPaletteWidth, 0, 3) : -1;
    private void ClickLeftPalette(bool right)
    {
        int h = LeftHeaderHit();
        if (h >= 0) { if (right) return; switch(h) { case 0: ShowTileFilter(); break; case 1: _tileFilterMode = (_tileFilterMode + 1) % 5; _tilePage = 0; break; case 2: _tilePage = Math.Max(0,_tilePage-1); break; case 3: _tilePage++; break; } return; }
        foreach (var p in LeftTiles()) if (MouseState.Position.X >= p.X && MouseState.Position.X < p.X+p.W && MouseState.Position.Y >= p.Y && MouseState.Position.Y < p.Y+p.H) {
            int id = _map.TileDefs[p.Index].Id;
            if (right) { if (!_favoriteTiles.Add(id)) _favoriteTiles.Remove(id); }
            else { _tileIdx = p.Index; RememberTile(p.Index); }
            return;
        }
    }
    private string? LeftPaletteHover()
    {
        if (!OverLeftPalette()) return null;
        int h = LeftHeaderHit();
        if (h >= 0) return h switch { 0 => "타일 검색 / 크기 설정", 1 => "필터: " + TileFilterNames[_tileFilterMode], 2 => "이전 페이지", _ => "다음 페이지" };
        foreach(var p in LeftTiles()) if (MouseState.Position.X >= p.X && MouseState.Position.X < p.X+p.W && MouseState.Position.Y >= p.Y && MouseState.Position.Y < p.Y+p.H) { var d = _map.TileDefs[p.Index]; return $"{d.Id}: {d.Name} | {(d.Blocked ? "차단" : "통행")} | 우클릭 즐겨찾기"; }
        return $"타일: {TileFilterNames[_tileFilterMode]} | {_tileQuery} | 페이지 {_tilePage+1}";
    }
    private static readonly string[] TileFilterNames = { "전체", "즐겨찾기", "최근 사용", "차단", "통행" };
    private void ShowTileFilter()
    {
        using var f = new Form { Text = "타일 팔레트 설정", Width = 420, Height = 250, StartPosition = FormStartPosition.CenterScreen };
        var panel = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, Padding = new Padding(12) }; f.Controls.Add(panel);
        panel.Controls.Add(new Label { Text = "타일 이름 또는 ID", AutoSize = true });
        var q = new TextBox { Text = _tileQuery, Width = 340 }; panel.Controls.Add(q);
        var mode = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 340 }; mode.Items.AddRange(TileFilterNames); mode.SelectedIndex = _tileFilterMode; panel.Controls.Add(mode);
        var size = new NumericUpDown { Minimum = 30, Maximum = 90, Increment = 6, Value = _tileThumb, Width = 120 }; panel.Controls.Add(new Label { Text = "썸네일 크기", AutoSize = true }); panel.Controls.Add(size);
        var ok = new Button { Text = "적용", DialogResult = DialogResult.OK }; panel.Controls.Add(ok); f.AcceptButton = ok;
        if (f.ShowDialog() == DialogResult.OK) { _tileQuery = q.Text.Trim(); _tileFilterMode = mode.SelectedIndex; _tileThumb = (int)size.Value; _tilePage = 0; }
    }
    private void DrawLeftPaletteHeader(Batch b)
    {
        b.Texture(0); b.Rect(0, PaletteTop, LeftPaletteWidth, ContentBottom-PaletteTop, new Color4(.10f,.12f,.16f,.98f));
        for(int i=0;i<4;i++) {
            float w=LeftPaletteWidth/4f, x=i*w, y=PaletteTop, cx=x+w/2, cy=y+16;
            b.Rect(x+2,y+2,w-4,28, i==1 && _tileFilterMode!=0 ? new Color4(.18f,.39f,.60f,1f) : new Color4(.24f,.28f,.34f,1f));
            var c=Color4.White;
            if(i==0){b.CircleOutline(cx-3,cy-3,6,16,2,c); b.Line(cx+2,cy+2,cx+8,cy+8,2,c);}
            else if(i==1){b.Line(cx-8,cy-7,cx+8,cy-7,2,c);b.Line(cx-8,cy-7,cx,cy+1,2,c);b.Line(cx+8,cy-7,cx,cy+1,2,c);b.Line(cx,cy+1,cx,cy+8,2,c);}
            else {float s=i==2?-1:1;b.Line(cx-5*s,cy-7,cx+4*s,cy,2,c);b.Line(cx+4*s,cy,cx-5*s,cy+7,2,c);}
        }
    }
}
