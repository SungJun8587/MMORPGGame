using System;
using System.Collections.Generic;
using System.Windows.Forms;

namespace Game.MapEditor;

public sealed partial class EditorWindow
{
    // One simultaneous pass; only replace isolated cells with the selected tile.
    private void SmoothTerrainRegion(bool diagonal)
    {
        if (Editing || _panning || _regionMode != RegionMode.None) return;
        if (!AllowLayer(Tool.Tile)) return;
        if (_region is not { } r || (long)r.W * r.H > RegionCellLimit)
        { Say("먼저 100만 셀 이하의 영역을 선택하세요"); return; }
        var target = CurrentTile();
        if (target == null) { Say("보정에 사용할 타일을 선택하세요"); return; }
        var compatible = new HashSet<ushort>();
        foreach (var d in _map.TileDefs)
            if (d.Blocked == target.Blocked) compatible.Add((ushort)d.Id);
        ushort id = (ushort)target.Id;
        var changes = new List<(int Index, ushort Old)>();
        for (int y = r.Y; y < r.Y + r.H; y++)
        for (int x = r.X; x < r.X + r.W; x++)
        {
            int i = y * _map.Width + x;
            ushort old = _map.Tiles[i];
            if (old == id || !compatible.Contains(old)) continue;
            if (_terrainMask.HasValue && old != _terrainMask.Value) continue;
            int count = 0;
            bool safe = true;
            for (int dy = -1; dy <= 1; dy++)
            for (int dx = -1; dx <= 1; dx++)
            {
                if ((dx == 0 && dy == 0) || (!diagonal && dx != 0 && dy != 0)) continue;
                int nx = x + dx, ny = y + dy;
                if (!_map.InBounds(nx, ny)) { safe = false; continue; }
                int j = ny * _map.Width + nx;
                if (_map.Blocked[j] != _map.Blocked[i]) { safe = false; continue; }
                if (_map.Tiles[j] == id) count++;
            }
            if (safe && count >= (diagonal ? 7 : 4)) changes.Add((i, old));
        }
        if (changes.Count == 0) { Say("보정 대상이 없습니다"); return; }
        if (MessageBox.Show($"{target.Name}: {changes.Count:N0}셀을 보정합니다.\n충돌, 오브젝트, 스폰, 경관은 변경하지 않습니다.\n의도적으로 배치한 작은 타일도 변경될 수 있습니다. 계속할까요?", "지형 경계 보정", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        void Apply(bool redo)
        {
            foreach (var c in changes) SetCell(false, c.Index, redo ? id : c.Old);
        }
        Apply(true);
        _history.Push(() => Apply(false), () => Apply(true), changes.Count * 48L);
        _dirtyFile = true;
        Say($"지형 경계 보정: {changes.Count:N0}셀 (Ctrl+Z 취소)");
    }
}
