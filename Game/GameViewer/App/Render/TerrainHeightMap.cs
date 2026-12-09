using System;
using System.IO;
using System.Text.Json;
using System.Collections.Generic;

namespace GameViewer.App.Render
{
    // Sparse surface-height preview. Not a collision or walkable-ground map.
    public sealed class TerrainHeightMap
    {
        private readonly Dictionary<int, float> _cells;
        private readonly int _width, _height;
        private readonly float _tileSize;
        public int Count => _cells.Count;
        private TerrainHeightMap(int width, int height, float tileSize, Dictionary<int, float> cells)
        { _width = width; _height = height; _tileSize = tileSize; _cells = cells; }

        public bool TryGetSurfaceHeight(float x, float y, out float height)
        {
            height = 0;
            if (!float.IsFinite(x) || !float.IsFinite(y) || x < 0 || y < 0 ||
                x >= _width * _tileSize || y >= _height * _tileSize) return false;
            return _cells.TryGetValue((int)(y / _tileSize) * _width + (int)(x / _tileSize), out height);
        }

        internal static TerrainHeightMap Load(string dir, int zoneId, int width, int height, float tileSize)
        {
            var empty = new TerrainHeightMap(width, height, tileSize, new Dictionary<int, float>());
            string path = Path.Combine(dir, $"zone{zoneId}.height.json");
            if (!File.Exists(path)) return empty;
            try
            {
                if (new FileInfo(path).Length > 16 * 1024 * 1024) throw new InvalidDataException("Height file too large");
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                var root = doc.RootElement;
                if (root.GetProperty("Version").GetInt32() != 1 || root.GetProperty("ZoneId").GetInt32() != zoneId ||
                    root.GetProperty("Width").GetInt32() != width || root.GetProperty("Height").GetInt32() != height ||
                    root.GetProperty("TileSize").GetSingle() != tileSize || root.GetProperty("Units").GetString() != "world" ||
                    root.GetProperty("Status").GetString() != "runtime-preview") throw new InvalidDataException("Height metadata mismatch");
                var cells = new Dictionary<int, float>();
                foreach (var cell in root.GetProperty("Cells").EnumerateArray())
                {
                    int x = cell.GetProperty("X").GetInt32(), y = cell.GetProperty("Y").GetInt32();
                    float h = cell.GetProperty("Height").GetSingle();
                    string kind = cell.GetProperty("Kind").GetString();
                    if (x < 0 || x >= width || y < 0 || y >= height || !float.IsFinite(h) || h < 0 || h > 64 ||
                        (kind != "UpperWater" && kind != "LowerWater" && kind != "WaterfallChannel"))
                        throw new InvalidDataException("Invalid height cell");
                    if (!cells.TryAdd(checked(y * width + x), h)) throw new InvalidDataException("Duplicate height cell");
                }
                return new TerrainHeightMap(width, height, tileSize, cells);
            }
            catch (Exception ex) when (ex is InvalidDataException || ex is IOException || ex is UnauthorizedAccessException || ex is JsonException ||
                ex is InvalidOperationException || ex is KeyNotFoundException || ex is FormatException || ex is OverflowException || ex is ArgumentException)
            {
                Console.Error.WriteLine($"Terrain height fallback: {path}: {ex.Message}");
                return empty;
            }
        }
    }
}
