using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;

namespace Game.MapEditor;

public sealed partial class EditorWindow
{
    private readonly Dictionary<int, (float X, float Y, float Zoom)> _viewBookmarks = new();

    private void CancelGesture()
    {
        if (_stroke != null)
            foreach (var cell in _stroke) SetCell(_strokeBlock, cell.Key, cell.Value.Old);
        if (_dragOrigin != null)
            foreach (var item in _dragOrigin) { item.Key.X = item.Value.X; item.Key.Y = item.Value.Y; }
        _stroke = null; _lastBrushCell = null; _dragOrigin = null;
        _shapeActive = _forestDrag = _marquee = _panning = false;
        _editButton = null; _panButton = null; _sortedStale = true;
        Say("Active gesture cancelled");
    }

    private void ShowWorkspace()
    {
        using var form = new Form { Text = $"맵 편집 작업실 — Zone {_map.ZoneId}", ClientSize = new Size(760, 650), StartPosition = FormStartPosition.CenterScreen, AutoScaleMode = AutoScaleMode.Dpi, MinimizeBox = false, MaximizeBox = false };
        var tabs = new TabControl { Dock = DockStyle.Fill };
        form.Controls.Add(tabs);
        FlowLayoutPanel Page(string title)
        {
            var page = new TabPage(title); tabs.TabPages.Add(page);
            var panel = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true, Padding = new Padding(16) };
            page.Controls.Add(panel); return panel;
        }
        void Label(FlowLayoutPanel panel, string text) => panel.Controls.Add(new Label { Text = text, AutoSize = true, Margin = new Padding(3, 10, 3, 4) });
        void Button(FlowLayoutPanel panel, string text, Action action) { var b = new Button { Text = text, Width = 320, Height = 34 }; b.Click += (_, _) => action(); panel.Controls.Add(b); }
        NumericUpDown Number(FlowLayoutPanel panel, string text, decimal min, decimal max, decimal value)
        {
            Label(panel, text); var n = new NumericUpDown { Minimum = min, Maximum = max, Value = Math.Clamp(value, min, max), Width = 300 }; panel.Controls.Add(n); return n;
        }
        ComboBox Choice(FlowLayoutPanel panel, string text, string[] items, int selected)
        {
            Label(panel, text); var c = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 420 }; c.Items.AddRange(items); if (items.Length > 0) c.SelectedIndex = Math.Clamp(selected, 0, items.Length - 1); panel.Controls.Add(c); return c;
        }
        var edit = Page("편집 도구");
        var tool = Choice(edit, "도구", new[] { "타일", "충돌", "오브젝트", "몬스터 스폰", "선택", "숲 배치" }, (int)_tool);
        var shape = Choice(edit, "그리기 방식", new[] { "브러시", "선", "사각형", "채운 사각형", "타원", "채운 타원", "영역 채우기" }, (int)_shape);
        var brush = Number(edit, "브러시 크기", 1, 32, _brush);
        var monster = Number(edit, "몬스터 ID", 1, uint.MaxValue, _monsterId);
        var count = Number(edit, "스폰 수량", 1, 999, _spawnCount);
        var radius = Number(edit, "스폰 반경", 1, 200, (decimal)_spawnRadius);
        Button(edit, "설정 적용 후 맵으로 돌아가기", () => { _tool = (Tool)tool.SelectedIndex; _shape = (Shape)shape.SelectedIndex; _brush = (int)brush.Value; _monsterId = (uint)monster.Value; _spawnCount = (uint)count.Value; _spawnRadius = (float)radius.Value; _palettePage = 0; form.Close(); });
        var nav = Page("좌표 / 북마크");
        var x = Number(nav, "셀 X", 0, Math.Max(0, _map.Width - 1), (decimal)Math.Clamp(_cam.X / _map.TileSize, 0, Math.Max(0, _map.Width - 1)));
        var y = Number(nav, "셀 Y", 0, Math.Max(0, _map.Height - 1), (decimal)Math.Clamp(_cam.Y / _map.TileSize, 0, Math.Max(0, _map.Height - 1)));
        Button(nav, "좌표로 이동", () => { _cam.X = ((float)x.Value + .5f) * _map.TileSize; _cam.Y = ((float)y.Value + .5f) * _map.TileSize; form.Close(); });
        Button(nav, "전체 맵 보기", () => { Fit(); form.Close(); });
        var slot = Number(nav, "북마크 슬롯 (현재 편집 세션)", 1, 9, 1);
        Button(nav, "현재 카메라 저장", () => { _viewBookmarks[(int)slot.Value] = (_cam.X, _cam.Y, _cam.Zoom); MessageBox.Show(form, "북마크 저장 완료"); });
        Button(nav, "북마크 이동", () => { if (_viewBookmarks.TryGetValue((int)slot.Value, out var v)) { _cam.X = v.X; _cam.Y = v.Y; _cam.SetZoom(v.Zoom); form.Close(); } else MessageBox.Show(form, "비어 있는 슬롯입니다."); });
        var tiles = Page("타일 검색 / 교체");
        var names = new string[_map.TileDefs.Count];
        for (int i = 0; i < names.Length; i++) names[i] = $"{_map.TileDefs[i].Id} — {_map.TileDefs[i].Name}";
        Label(tiles, "이름 또는 ID 검색"); var search = new TextBox { Width = 420 }; tiles.Controls.Add(search);
        var source = Choice(tiles, "검색 결과 / 원본 타일", names, _tileIdx);
        var target = Choice(tiles, "교체할 타일", names, _tileIdx);
        var indices = new List<int>();
        void Filter() { source.Items.Clear(); indices.Clear(); for (int i = 0; i < names.Length; i++) if (names[i].Contains(search.Text, StringComparison.OrdinalIgnoreCase)) { indices.Add(i); source.Items.Add(names[i]); } if (indices.Count > 0) source.SelectedIndex = 0; }
        Filter(); if (_tileIdx >= 0 && _tileIdx < indices.Count) source.SelectedIndex = _tileIdx;
        search.TextChanged += (_, _) => Filter();
        Button(tiles, "선택 타일로 그리기", () => { if (source.SelectedIndex < 0) return; _tileIdx = indices[source.SelectedIndex]; _tool = Tool.Tile; _palettePage = _tileIdx / (Math.Max(1, (int)((_cam.Width - 18f) / 36f)) * 2); form.Close(); });
        Label(tiles, "전체 논리 타일만 교체합니다. 충돌, 오브젝트, 경관 PNG는 유지됩니다.");
        Button(tiles, "전체 맵 타일 교체", () => {
            if (!AllowLayer(Tool.Tile)) { MessageBox.Show(form, "지형 레이어 잠금을 해제하세요."); return; }
            if (source.SelectedIndex < 0 || target.SelectedIndex < 0) return;
            int from = _map.TileDefs[indices[source.SelectedIndex]].Id, to = _map.TileDefs[target.SelectedIndex].Id;
            if (from == to) return;
            var changes = new Dictionary<int, (int Old, int New)>();
            for (int i = 0; i < _map.Tiles.Length; i++) if (_map.Tiles[i] == from) changes.Add(i, (from, to));
            if (changes.Count == 0) { MessageBox.Show(form, "교체할 타일이 없습니다."); return; }
            if (MessageBox.Show(form, $"{changes.Count:N0}개 셀을 교체할까요? 기존 브러시 마스크는 적용되지 않습니다.", "타일 교체", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            foreach (var cell in changes) SetCell(false, cell.Key, cell.Value.New);
            PushChanges(false, changes); Say($"Replaced {changes.Count} tiles; Ctrl+Z to undo"); form.Close();
        });
        var view = Page("표시 / 저장");
        void Toggle(string text, bool value, Action<bool> setter) { var c = new CheckBox { Text = text, Checked = value, AutoSize = true }; c.CheckedChanged += (_, _) => setter(c.Checked); view.Controls.Add(c); }
        Toggle("격자", _showGrid, v => _showGrid = v); Toggle("충돌", _showCollision, v => _showCollision = v); Toggle("오브젝트", _showObjects, v => _showObjects = v); Toggle("스폰", _showSpawns, v => _showSpawns = v); Toggle("청크 격자", _showChunkGrid, v => _showChunkGrid = v); Toggle("경관", _showLandscape, v => _showLandscape = v); Toggle("스냅", _snap, v => _snap = v); Toggle("원형 브러시", _roundBrush, v => _roundBrush = v);
        Button(view, "맵 저장", () => { Save(); MessageBox.Show(form, _dirtyFile ? "저장 실패: " + _msg : "저장 완료"); });
        Button(view, "복구 스냅샷", () => { BackupRecovery(true); MessageBox.Show(form, _msg); });
        Button(view, "닫기", () => form.Close());
        Game.Tool.StudioTheme.Apply(form); form.ShowDialog();
    }
}
