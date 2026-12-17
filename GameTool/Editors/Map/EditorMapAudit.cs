using System;
using System.Collections.Generic;
using System.IO;
using System.Windows.Forms;

namespace Game.MapEditor;

public sealed partial class EditorWindow
{
    private sealed class MapAuditResult
    {
        public int Errors, Warnings;
        public readonly List<string> Details = new();
        public void Add(bool error, string message)
        {
            if (error) Errors++; else Warnings++;
            if (Details.Count < 10000) Details.Add((error ? "ERROR: " : "WARN: ") + message);
        }
        public string Summary => $"오류 {Errors:N0} / 경고 {Warnings:N0} (상세 최대 10,000건)";
    }

    private MapAuditResult InspectMap()
    {
        var r = new MapAuditResult();
        long cells = (long)_map.Width * _map.Height;
        var tiles = _map.Tiles;
        var blocked = _map.Blocked;
        bool shape = _map.Width > 0 && _map.Height > 0 && cells <= int.MaxValue &&
            tiles != null && blocked != null && tiles.LongLength == cells && blocked.LongLength == cells;
        bool geometry = shape && float.IsFinite(_map.TileSize) && _map.TileSize > 0 &&
            float.IsFinite(_map.WorldWidth) && float.IsFinite(_map.WorldHeight) && _map.WorldWidth > 0 && _map.WorldHeight > 0;
        if (!shape) r.Add(true, "맵 크기와 타일/충돌 배열 길이가 일치하지 않습니다.");
        if (!geometry) r.Add(true, "맵 좌표 범위 또는 타일 크기가 잘못되었습니다.");
        if (_map.ZoneId <= 0) r.Add(true, "Zone ID가 유효하지 않습니다.");
        var ids = new HashSet<int>();
        var missing = new Dictionary<int, long>();
        void Sprite(string name, string owner)
        {
            if (string.IsNullOrEmpty(name)) return;
            if (_atlas == null || !_atlas.TryGetUv(name, out _, out _, out _, out _))
                r.Add(false, $"{owner}: 아틀라스 참조 확인 필요 ({name})");
        }
        foreach (var d in _map.TileDefs)
        {
            if (!ids.Add(d.Id)) r.Add(true, $"중복 타일 ID {d.Id}");
            if (d.Id < 0 || d.Id > ushort.MaxValue) r.Add(true, $"타일 ID 범위 초과 {d.Id}");
            Sprite(d.Sprite, $"Tile {d.Id}");
        }
        if (shape && tiles != null && blocked != null)
        {
            long unusual = 0;
            for (int i = 0; i < tiles.Length; i++)
            {
                int id = tiles[i];
                if (!ids.Contains(id)) { missing.TryGetValue(id, out long n); missing[id] = n + 1; }
                if (blocked[i] > 1) unusual++;
            }
            foreach (var pair in missing) r.Add(true, $"미정의 타일 ID {pair.Key}: {pair.Value:N0}셀");
            if (unusual > 0) r.Add(false, $"0/1 이외 충돌 값: {unusual:N0}셀 (서버 의미 확인 필요)");
        }
        foreach (var pair in _map.Templates)
        {
            var t = pair.Value;
            if (!float.IsFinite(t.Width) || !float.IsFinite(t.Height) || t.Width <= 0 || t.Height <= 0)
                r.Add(false, $"템플릿 크기 확인 필요: {pair.Key}");
            Sprite(t.Sprite, $"Template {pair.Key}");
        }
        int index = 0;
        foreach (var o in _map.Objects)
        {
            index++;
            if (string.IsNullOrEmpty(o.Template) || !_map.Templates.ContainsKey(o.Template)) r.Add(true, $"Object #{index}: 미정의 템플릿");
            if (!float.IsFinite(o.X) || !float.IsFinite(o.Y) || !float.IsFinite(o.Scale) || !float.IsFinite(o.Rotation) || o.Scale <= 0)
                r.Add(true, $"Object #{index}: 잘못된 좌표/변환");
            else if (geometry && (o.X < 0 || o.Y < 0 || o.X > _map.WorldWidth || o.Y > _map.WorldHeight)) r.Add(false, $"Object #{index}: 맵 밖 앵커");
        }
        index = 0;
        foreach (var s in _map.Spawns)
        {
            index++;
            if (!float.IsFinite(s.X) || !float.IsFinite(s.Y) || !float.IsFinite(s.Radius) || s.Radius <= 0 || s.Count == 0 || s.MonsterId == 0 ||
                (geometry && (s.X < 0 || s.Y < 0 || s.X >= _map.WorldWidth || s.Y >= _map.WorldHeight)))
            { r.Add(true, $"Spawn #{index}: 잘못된 좌표/반경/수량/ID"); continue; }
            if (geometry && !SpawnCenterValid(s.X, s.Y)) r.Add(false, $"Spawn #{index}: 중심 충돌");
            if (geometry && ((double)s.X-s.Radius < 0 || (double)s.Y-s.Radius < 0 || (double)s.X+s.Radius > _map.WorldWidth || (double)s.Y+s.Radius > _map.WorldHeight)) r.Add(false, $"Spawn #{index}: 반경 경계 초과");
        }
        return r;
    }

    private bool ShowMapAudit(bool exporting)
    {
        if (Editing) { Say("Finish editing before validation"); return false; }
        MapAuditResult r;
        try { r = InspectMap(); }
        catch (Exception ex) { Say("Map validation failed: " + ex.Message); return false; }
        if (exporting && r.Errors == 0 && r.Warnings == 0) return true;
        using var form = new Form { Text = "맵 통합 검증", Width = 850, Height = 600, StartPosition = FormStartPosition.CenterScreen };
        var header = new Label { Dock = DockStyle.Top, Height = 75, Text = $"Zone {_map.ZoneId} | {r.Summary}\n로컬 맵 검사: 서버 몬스터 DB 및 경관 파일 전체 검사는 별도입니다." };
        var list = new ListBox { Dock = DockStyle.Fill, HorizontalScrollbar = true };
        list.Items.AddRange(r.Details.ToArray());
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 45 };
        var save = new Button { Text = "보고서 저장", AutoSize = true };
        save.Click += (_, _) => {
            using var dlg = new SaveFileDialog { Filter = "Text report|*.txt", FileName = $"Zone{_map.ZoneId}_Validation.txt" };
            if (dlg.ShowDialog(form) != DialogResult.OK) return;
            try { File.WriteAllText(dlg.FileName, $"Zone {_map.ZoneId} | {r.Summary}\n" + string.Join(Environment.NewLine, r.Details), new System.Text.UTF8Encoding(true)); }
            catch (Exception ex) { MessageBox.Show(form, ex.Message); }
        };
        var close = new Button { Text = exporting ? "취소" : "닫기", AutoSize = true, DialogResult = DialogResult.Cancel };
        buttons.Controls.Add(save); buttons.Controls.Add(close);
        if (exporting && r.Errors == 0)
        {
            var proceed = new Button { Text = "경고 확인 후 내보내기", AutoSize = true, DialogResult = DialogResult.OK };
            buttons.Controls.Add(proceed);
        }
        form.Controls.Add(list); form.Controls.Add(header); form.Controls.Add(buttons); form.CancelButton = close;
        bool approved = form.ShowDialog() == DialogResult.OK;
        Say(r.Summary);
        return exporting && r.Errors == 0 && approved;
    }
    private void AuditMap() => ShowMapAudit(false);
}
