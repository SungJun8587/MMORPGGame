using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Windows.Forms;

namespace Game.MapEditor;

public sealed partial class EditorWindow
{
    private const long PrefabFileLimit = 32L * 1024 * 1024;
    public sealed class TerrainPrefab
    {
        public int Version { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public float TileSize { get; set; }
        public ushort[]? Tiles { get; set; }
        public byte[]? Blocks { get; set; }
    }

    private string PrefabDirectory()
    {
        string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GameTool", "MapEditor", "Prefabs");
        Directory.CreateDirectory(path);
        return path;
    }

    private void ValidatePrefab(TerrainPrefab p)
    {
        if (p.Version != 1 || p.Width <= 0 || p.Height <= 0 || (long)p.Width * p.Height > RegionCellLimit)
            throw new InvalidDataException("지원하지 않는 프리팹 버전 또는 영역 크기입니다.");
        int count = p.Width * p.Height;
        if (p.Tiles == null || p.Blocks == null || p.Tiles.Length != count || p.Blocks.Length != count)
            throw new InvalidDataException("프리팹 배열 크기가 올바르지 않습니다.");
        if (!float.IsFinite(p.TileSize) || p.TileSize <= 0 || p.TileSize != _map.TileSize)
            throw new InvalidDataException("현재 맵과 타일 크기가 다릅니다.");
        var ids = new HashSet<ushort>();
        foreach (var t in _map.TileDefs) if (t.Id >= 0 && t.Id <= ushort.MaxValue) ids.Add((ushort)t.Id);
        foreach (ushort id in p.Tiles)
            if (!ids.Contains(id)) throw new InvalidDataException($"현재 맵에 없는 타일 ID: {id}");
    }

    private void SaveTerrainPrefab()
    {
        if (Editing || _panning) return;
        if (_regionClipboard is not { } s) { Say("먼저 영역을 복사하세요"); return; }
        var p = new TerrainPrefab { Version = 1, Width = s.W, Height = s.H, TileSize = _map.TileSize, Tiles = s.Tiles, Blocks = s.Blocks };
        ValidatePrefab(p);
        using var dialog = new SaveFileDialog { Title = "지형 프리팹 저장", InitialDirectory = PrefabDirectory(), Filter = "Terrain prefab (*.prefab.json)|*.prefab.json", DefaultExt = "prefab.json", AddExtension = true, OverwritePrompt = true };
        if (dialog.ShowDialog() != DialogResult.OK) return;
        string temp = dialog.FileName + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, p);
                stream.Flush(true);
            }
            File.Move(temp, dialog.FileName, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
        Say($"프리팹 저장: {s.W} x {s.H}");
    }

    private void LoadTerrainPrefab()
    {
        if (Editing || _panning) return;
        using var dialog = new OpenFileDialog { Title = "지형 프리팹 불러오기", InitialDirectory = PrefabDirectory(), Filter = "Terrain prefab (*.prefab.json)|*.prefab.json", CheckFileExists = true, Multiselect = false };
        if (dialog.ShowDialog() != DialogResult.OK) return;
        TerrainPrefab p;
        using (var stream = new FileStream(dialog.FileName, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            if (stream.Length > PrefabFileLimit) throw new InvalidDataException("프리팹 파일은 최대 32 MiB입니다.");
            p = JsonSerializer.Deserialize<TerrainPrefab>(stream) ?? throw new InvalidDataException("빈 프리팹입니다.");
        }
        ValidatePrefab(p);
        if (MessageBox.Show($"{p.Width} x {p.Height} 셀. 타일 ID가 같아도 Zone별 이미지 정의가 다를 수 있습니다. 불러오겠습니까?", "프리팹 불러오기", MessageBoxButtons.YesNo, MessageBoxIcon.Information, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        _regionClipboard = (p.Width, p.Height, p.Tiles!, p.Blocks!);
        BeginRegionPaste();
    }
}
