using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Text.Json;
using System.Windows.Forms;
using GameViewer.Core.Data;
using GameViewer.Core.Logic;
using GameViewer.App.Render;

namespace GameViewer.App
{
    public sealed partial class GameCanvas
    {
        private sealed class SavedMapPin
        {
            public uint Zone { get; set; }
            public float X { get; set; }
            public float Y { get; set; }
        }
        private string PinPath => Path.Combine(Path.GetDirectoryName(_settingsPath), "map_pin.json");
        private void SaveMapPin(int sx, int sy)
        {
            if (_session == null || _data == null) return;
            var m = WindowsHud.MapProj(_data, _view);
            float x = m.ToWorldX(sx), y = m.ToWorldY(sy);
            if (!float.IsFinite(x) || !float.IsFinite(y) || x < _data.WorldMinX || x > _data.WorldMaxX || y < _data.WorldMinY || y > _data.WorldMaxY) return;
            try { File.WriteAllText(PinPath, JsonSerializer.Serialize(new SavedMapPin { Zone = _session.ZoneId, X = x, Y = y })); }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "핀 저장 실패"); return; }
            _view.MapSearchZone = _session.ZoneId; _view.MapSearchName = "저장 핀"; _view.MapSearchX = x; _view.MapSearchY = y; Invalidate();
        }
        private void ShowSavedPin()
        {
            if (_session == null || _data == null) return;
            SavedMapPin pin;
            try { pin = File.Exists(PinPath) ? JsonSerializer.Deserialize<SavedMapPin>(File.ReadAllText(PinPath)) : null; }
            catch (Exception) { pin = null; }
            if (pin == null) { MessageBox.Show(this, "월드맵에서 우클릭하여 핀을 저장하세요."); return; }
            if (pin.Zone != _session.ZoneId) { MessageBox.Show(this, "저장 핀: Zone " + pin.Zone + " (Ctrl+Z로 관문 확인)"); return; }
            if (!float.IsFinite(pin.X) || !float.IsFinite(pin.Y) || pin.X < _data.WorldMinX || pin.X > _data.WorldMaxX || pin.Y < _data.WorldMinY || pin.Y > _data.WorldMaxY) return;
            _view.MapSearchZone = pin.Zone; _view.MapSearchName = "저장 핀"; _view.MapSearchX = pin.X; _view.MapSearchY = pin.Y;
            var m = WindowsHud.MapProj(_data, _view); m.Zoom = Math.Max(2f, m.Zoom); m.CenterX = pin.X; m.CenterY = pin.Y; m.Clamp();
            _view.MapZoom = m.Zoom; _view.MapCx = m.CenterX; _view.MapCy = m.CenterY; Invalidate();
        }
        private void ShowZoneAtlas()
        {
            if (_session == null || _data == null) return;
            var session = _session; uint current = session.ZoneId;
            var zones = new SortedSet<uint> { current };
            var edges = new Dictionary<uint, List<uint>>();
            try {
                foreach (string table in new[] { "ZoneRule", "ZoneLink" }) {
                    string path = Path.Combine(_loader.DataDir, table + ".json"); if (!File.Exists(path)) continue;
                    using var doc = JsonDocument.Parse(File.ReadAllText(path));
                    foreach (var row in doc.RootElement.GetProperty(table).EnumerateArray()) {
                        uint from = row.GetProperty("ZoneId").GetUInt32(); if (from == 0) continue; zones.Add(from);
                        if (table == "ZoneLink" && row.TryGetProperty("TargetZone", out var target) && target.TryGetUInt32(out uint to) && to != 0) {
                            zones.Add(to); if (!edges.TryGetValue(from, out var list)) edges[from] = list = new List<uint>(); list.Add(to);
                        }
                    }
                }
            } catch (Exception ex) { MessageBox.Show(this, ex.Message, "Zone 데이터 읽기 실패"); return; }
            using var form = new Form { Text = "전체 Zone 지도 / 관문", ClientSize = new Size(760, 520), StartPosition = FormStartPosition.CenterParent, BackColor = Color.FromArgb(24,30,29), ForeColor = Color.Wheat };
            using var listBox = new ListBox { Dock = DockStyle.Left, Width = 180, BackColor = form.BackColor, ForeColor = form.ForeColor };
            using var preview = new PictureBox { Dock = DockStyle.Fill, SizeMode = PictureBoxSizeMode.Zoom };
            using var info = new Label { Dock = DockStyle.Bottom, Height = 58, ForeColor = Color.Wheat };
            using var go = new Button { Dock = DockStyle.Bottom, Height = 32, Text = "첫 관문으로 이동", Enabled = false };
            var ids = new List<uint>(zones); foreach (uint id in ids) listBox.Items.Add("Zone " + id + " " + ZoneTheme.NameOf(id));
            ZoneGate next = null;
            listBox.SelectedIndexChanged += (_, __) => {
                if (listBox.SelectedIndex < 0) return; uint dest = ids[listBox.SelectedIndex]; next = null; go.Enabled = false;
                var old = preview.Image; preview.Image = null; old?.Dispose();
                try { var d = dest == current ? _data : GameData.Load(_loader.DataDir, dest);
                    if (d.Map != null) { string file = Path.Combine(d.MapDir, "Zone" + d.Map.ZoneId, "Overview.png"); if (File.Exists(file)) { using var b = new Bitmap(file); preview.Image = new Bitmap(b); } }
                } catch (Exception) { }
                var route = FindZoneRoute(edges, current, dest);
                info.Text = (preview.Image == null ? "지도 이미지 없음. " : "") + (route.Count == 0 ? "연결 경로 없음" : string.Join(" → ", route));
                if (route.Count > 1) { next = _data.Gates.Find(g => g.TargetZone == route[1]); go.Enabled = next != null; }
            };
            go.Click += (_, __) => { if (next != null) form.DialogResult = DialogResult.OK; };
            form.Controls.Add(preview); form.Controls.Add(info); form.Controls.Add(go); form.Controls.Add(listBox); listBox.SelectedIndex = ids.IndexOf(current);
            var result = form.ShowDialog(this); var img = preview.Image; preview.Image = null; img?.Dispose();
            if (result == DialogResult.OK && next != null && _session == session && session.ZoneId == current) GoToGate(next, Now);
        }
        private static List<uint> FindZoneRoute(Dictionary<uint, List<uint>> edges, uint start, uint end)
        {
            var queue = new Queue<uint>(); var parent = new Dictionary<uint,uint> { [start] = start }; queue.Enqueue(start);
            while (queue.Count > 0) { uint z = queue.Dequeue(); if (z == end) { var path = new List<uint> { z }; while (z != start) { z = parent[z]; path.Add(z); } path.Reverse(); return path; }
                if (edges.TryGetValue(z, out var links)) foreach (uint n in links) if (!parent.ContainsKey(n)) { parent[n] = z; queue.Enqueue(n); } }
            return new List<uint>();
        }
    }
}
