using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Windows.Forms;

namespace Game.MapEditor;

public sealed partial class EditorWindow
{
    private enum VariationMode { Single, Weighted, Pattern }
    private VariationMode _variationMode;
    private bool _variationStroke;
    public sealed class VariationPreset
    {
        public int Version { get; set; } = 1;
        public int Mode { get; set; }
        public int Seed { get; set; } = 12345;
        public int PatternWidth { get; set; } = 2;
        public int[] Ids { get; set; } = Array.Empty<int>();
        public int[] Weights { get; set; } = Array.Empty<int>();
    }
    private VariationPreset _variation = new();
    private void ValidateVariation(VariationPreset p)
    {
        if (p.Version != 1 || p.Mode < 0 || p.Mode > 2 || p.Ids == null || p.Weights == null || p.Ids.Length < 1 || p.Ids.Length > 64 || p.Ids.Length != p.Weights.Length || p.PatternWidth < 1 || p.PatternWidth > 64 || (p.Mode == (int)VariationMode.Pattern && (p.PatternWidth > p.Ids.Length || p.Ids.Length % p.PatternWidth != 0)))
            throw new InvalidDataException("브러시 프리셋 크기 또는 버전 오류");
        var ids = new HashSet<int>();
        foreach (var t in _map.TileDefs) ids.Add(t.Id);
        for (int i = 0; i < p.Ids.Length; i++)
            if (p.Ids[i] < 0 || p.Ids[i] > ushort.MaxValue || !ids.Contains(p.Ids[i]) || p.Weights[i] < 1 || p.Weights[i] > 10000)
                throw new InvalidDataException("잘못된 타일 ID 또는 가중치");
    }
    private void SetVariationMode(VariationMode mode)
    {
        if (mode != VariationMode.Single && _variation.Ids.Length == 0) { ConfigureVariation(); if (_variation.Ids.Length == 0) return; }
        if (mode == VariationMode.Pattern && (_variation.PatternWidth > _variation.Ids.Length || _variation.Ids.Length % _variation.PatternWidth != 0)) { Say("패턴 너비가 타일 개수와 맞지 않습니다"); return; }
        _variationMode = mode;
        if (mode != VariationMode.Single) { _tool = Tool.Tile; _shape = Shape.Brush; }
        Say("Tile brush: " + mode);
    }
    private int VariationTile(int x, int y, int fallback)
    {
        var p = _variation;
        if (p.Ids.Length == 0) return fallback;
        if (_variationMode == VariationMode.Pattern)
            return p.Ids[(y % (p.Ids.Length / p.PatternWidth)) * p.PatternWidth + x % p.PatternWidth];
        if (_variationMode != VariationMode.Weighted) return fallback;
        uint h;
        unchecked { h = (uint)p.Seed ^ ((uint)x * 0x9E3779B9u) ^ ((uint)y * 0x85EBCA6Bu); h ^= h >> 16; h *= 0x7FEB352Du; h ^= h >> 15; h *= 0x846CA68Bu; h ^= h >> 16; }
        int total = 0; foreach (int w in p.Weights) total += w;
        int n = (int)(h % (uint)total);
        for (int i = 0; i < p.Ids.Length; i++) { n -= p.Weights[i]; if (n < 0) return p.Ids[i]; }
        return fallback;
    }
    private void ConfigureVariation()
    {
        using var form = new Form { Text = "멀티 타일 브러시", Width = 560, Height = 560, StartPosition = FormStartPosition.CenterScreen, MinimizeBox = false, MaximizeBox = false };
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 6, Padding = new Padding(10) };
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 30)); layout.RowStyles.Add(new RowStyle(SizeType.Percent, 60)); layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 40)); layout.RowStyles.Add(new RowStyle(SizeType.Percent, 40)); layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 40)); layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 40));
        var list = new ListBox { Dock = DockStyle.Fill, SelectionMode = SelectionMode.MultiExtended };
        foreach (var t in _map.TileDefs) list.Items.Add($"{t.Id}: {t.Name}");
        var input = new TextBox { Dock = DockStyle.Fill, Multiline = true, ScrollBars = ScrollBars.Vertical };
        for (int i = 0; i < _variation.Ids.Length; i++) input.AppendText($"{_variation.Ids[i]}:{_variation.Weights[i]}\r\n");
        var add = new Button { Text = "선택 타일 추가 (가중치 1)", Dock = DockStyle.Fill };
        add.Click += (_, _) => { foreach (int i in list.SelectedIndices) input.AppendText($"{_map.TileDefs[i].Id}:1\r\n"); };
        var options = new FlowLayoutPanel { Dock = DockStyle.Fill };
        var seed = new NumericUpDown { Minimum = int.MinValue, Maximum = int.MaxValue, Value = _variation.Seed, Width = 120 };
        var width = new NumericUpDown { Minimum = 1, Maximum = 64, Value = Math.Max(1, _variation.Ids.Length == 0 ? 1 : _variation.PatternWidth), Width = 60 };
        options.Controls.Add(new Label { Text = "시드", AutoSize = true }); options.Controls.Add(seed); options.Controls.Add(new Label { Text = "패턴 너비", AutoSize = true }); options.Controls.Add(width);
        var ok = new Button { Text = "적용", Dock = DockStyle.Fill };
        ok.Click += (_, _) => { try { var ids = new List<int>(); var weights = new List<int>(); foreach (string line in input.Lines) { if (string.IsNullOrWhiteSpace(line)) continue; var parts = line.Split(':'); if (parts.Length != 2) throw new FormatException("ID:가중치 형식으로 입력하세요."); ids.Add(int.Parse(parts[0])); weights.Add(int.Parse(parts[1])); } var p = new VariationPreset { Mode = (int)_variationMode, Seed = (int)seed.Value, PatternWidth = (int)width.Value, Ids = ids.ToArray(), Weights = weights.ToArray() }; ValidateVariation(p); _variation = p; form.DialogResult = DialogResult.OK; } catch (Exception ex) { MessageBox.Show(ex.Message, "브러시 설정"); } };
        layout.Controls.Add(new Label { Text = "타일 선택 / 아래 목록은 ID:가중치 (행 우선 패턴 순서)", AutoSize = true }); layout.Controls.Add(list); layout.Controls.Add(add); layout.Controls.Add(input); layout.Controls.Add(options); layout.Controls.Add(ok); form.Controls.Add(layout); form.ShowDialog();
    }
    private void SaveVariation()
    {
        _variation.Mode = (int)_variationMode; ValidateVariation(_variation);
        using var d = new SaveFileDialog { Filter = "Brush preset (*.brush.json)|*.brush.json", DefaultExt = "brush.json", AddExtension = true, OverwritePrompt = true, InitialDirectory = PrefabDirectory() };
        if (d.ShowDialog() != DialogResult.OK) return;
        string temp = d.FileName + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try { File.WriteAllText(temp, JsonSerializer.Serialize(_variation)); File.Move(temp, d.FileName, true); } finally { if (File.Exists(temp)) File.Delete(temp); }
        Say("Brush preset saved");
    }
    private void LoadVariation()
    {
        using var d = new OpenFileDialog { Filter = "Brush preset (*.brush.json)|*.brush.json", InitialDirectory = PrefabDirectory(), CheckFileExists = true };
        if (d.ShowDialog() != DialogResult.OK) return;
        using var stream = File.OpenRead(d.FileName);
        if (stream.Length > 65536) throw new InvalidDataException("브러시 파일 크기 초과");
        var p = JsonSerializer.Deserialize<VariationPreset>(stream) ?? throw new InvalidDataException("빈 프리셋"); ValidateVariation(p); _variation = p; SetVariationMode((VariationMode)p.Mode);
    }
}
