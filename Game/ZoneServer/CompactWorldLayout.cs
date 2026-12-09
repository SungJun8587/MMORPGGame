using System;
using System.IO;
using System.Text.Json;

namespace Game.ZoneServer;

internal static class CompactWorldLayout
{
    // Explicit per-zone activation file; absent means legacy settings remain untouched.
    internal static bool TryApply(ZoneServerOptions options, out string error)
    {
        error = "";
        if (options.ZoneId is not (1 or 2) || string.IsNullOrEmpty(options.GameDataDir)) return true;
        string path = Path.Combine(options.GameDataDir, "Maps", $"zone{options.ZoneId}.layout.json");
        if (!File.Exists(path)) return true;
        try
        {
            using var layout = JsonDocument.Parse(File.ReadAllText(path));
            var l = layout.RootElement;
            using var map = JsonDocument.Parse(File.ReadAllText(Path.Combine(options.GameDataDir, "Maps", $"zone{options.ZoneId}.map.json")));
            var m = map.RootElement;
            if (l.GetProperty("ZoneId").GetUInt32() != options.ZoneId ||
                m.GetProperty("ZoneId").GetUInt32() != options.ZoneId ||
                m.GetProperty("Width").GetInt32() != 250 || m.GetProperty("Height").GetInt32() != 250 ||
                m.GetProperty("TileSize").GetSingle() != 2f ||
                l.GetProperty("WorldWidth").GetSingle() != 500f || l.GetProperty("WorldHeight").GetSingle() != 500f ||
                (m.TryGetProperty("WorldWidth", out var mw) && mw.GetSingle() != 500f) ||
                (m.TryGetProperty("WorldHeight", out var mh) && mh.GetSingle() != 500f))
                throw new InvalidDataException("layout and map dimensions disagree");
            float x = l.GetProperty("SpawnX").GetSingle(), y = l.GetProperty("SpawnY").GetSingle();
            if (!float.IsFinite(x) || !float.IsFinite(y) || x < 1 || x > 499 || y < 1 || y > 499)
                throw new InvalidDataException("spawn outside compact world");
            options.MinX = options.MinY = 0f;
            options.MaxX = options.MaxY = 500f;
            options.SpawnX = x; options.SpawnY = y;
            return true;
        }
        catch (InvalidDataException ex)
        {
            error = ex.Message;
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or System.Collections.Generic.KeyNotFoundException or FormatException or OverflowException)
        {
            error = ex.Message;
            return false;
        }
    }
}
