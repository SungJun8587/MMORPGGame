using System;
using System.IO;
using System.Linq;
using Game.MapCore;

namespace Game.MapEditor;

internal static class MapRecovery
{
    private static string Folder(string path) => Path.GetFullPath(path) + ".recovery";

    public static void SaveAtomic(string path, MapFile map)
    {
        path = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp.map.json";
        try
        {
            if (!MapIo.Save(temp, map, out string error)) throw new IOException(error);
            if (MapIo.Load(temp, out string readError) == null) throw new IOException(readError);
            if (File.Exists(path)) File.Replace(temp, path, path + "." + Guid.NewGuid().ToString("N") + ".bak");
            else File.Move(temp, path);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    public static void Snapshot(string path, MapFile map)
    {
        string folder = Folder(path);
        Directory.CreateDirectory(folder);
        SaveAtomic(Path.Combine(folder, DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fffffff") + "-" + Guid.NewGuid().ToString("N") + ".map.json"), map);
    }

    public static string? Latest(string path)
    {
        string folder = Folder(path);
        if (!Directory.Exists(folder)) return null;
        DateTime saved = File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue;
        return Directory.EnumerateFiles(folder, "*.map.json")
            .Where(p => !p.EndsWith(".tmp.map.json", StringComparison.OrdinalIgnoreCase) && File.GetLastWriteTimeUtc(p) > saved)
            .OrderByDescending(p => File.GetLastWriteTimeUtc(p)).FirstOrDefault();
    }
}
