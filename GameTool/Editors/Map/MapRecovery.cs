using System;
using System.IO;
using System.Linq;
using Game.MapCore;

namespace Game.MapEditor;

internal static class MapRecovery
{
    private const int KeepCount = 30;
    private const long KeepBytes = 512L * 1024 * 1024;

    private static string Folder(string path) => Path.GetFullPath(path) + ".recovery";

    public static void SaveAtomic(string path, MapFile map)
    {
        path = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp.map.json";
        try
        {
            if (!MapIo.Save(temp, map, out string error)) throw new IOException(error);
            if (MapIo.Load(temp, out string readError) is not MapFile check || !Valid(check, map.ZoneId))
                throw new IOException("Saved map validation failed: " + readError);
            if (File.Exists(path)) File.Replace(temp, path, path + "." + Guid.NewGuid().ToString("N") + ".bak");
            else File.Move(temp, path);
        }
        finally { try { if (File.Exists(temp)) File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
        Prune(Path.GetDirectoryName(path)!, Path.GetFileName(path) + ".*.bak", 10);
    }

    public static void Snapshot(string path, MapFile map)
    {
        string folder = Folder(path);
        Directory.CreateDirectory(folder);
        SaveAtomic(Path.Combine(folder, DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fffffff") + "-" + Guid.NewGuid().ToString("N") + ".map.json"), map);
        Prune(folder, "*.map.json", KeepCount);
    }

    // Retention is best effort; never report a committed save as failed.
    private static void Prune(string folder, string pattern, int count)
    {
        try
        {
            var files = new DirectoryInfo(folder).EnumerateFiles(pattern)
                .Where(f => !f.Name.EndsWith(".tmp.map.json", StringComparison.OrdinalIgnoreCase))
                .Where(f => pattern != "*.map.json" || IsSnapshotName(f.Name))
                .Where(f => pattern == "*.map.json" || IsSaveBackupName(f.Name, pattern))
                .OrderByDescending(f => f.LastWriteTimeUtc).ThenByDescending(f => f.Name).ToArray();
            long bytes = 0;
            for (int i = 0; i < files.Length; i++)
            {
                bytes += files[i].Length;
                if (i > 0 && (i >= count || bytes > KeepBytes)) files[i].Delete();
            }
        }
        catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static bool IsSnapshotName(string name)
    {
        return name.Length == 65 && name.EndsWith(".map.json", StringComparison.OrdinalIgnoreCase)
            && Guid.TryParseExact(name.Substring(24, 32), "N", out _);
    }

    private static bool IsSaveBackupName(string name, string pattern)
    {
        string prefix = pattern.Substring(0, pattern.Length - 5);
        return name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && name.Length == prefix.Length + 36
            && Guid.TryParseExact(name.Substring(prefix.Length, 32), "N", out _);
    }

    public static bool Valid(MapFile map, uint zoneId)
    {
        long cells = (long)map.Width * map.Height;
        return map.ZoneId != 0 && (zoneId == 0 || map.ZoneId == zoneId)
            && map.Width > 0 && map.Height > 0 && cells <= MapFile.MaxCells
            && map.Tiles != null && map.Blocked != null
            && map.Tiles.LongLength == cells && map.Blocked.LongLength == cells;
    }

    public static string[] Candidates(string path, bool newerOnly)
    {
        string folder = Folder(path);
        DateTime saved = newerOnly && File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue;
        var files = Directory.Exists(folder)
            ? new DirectoryInfo(folder).EnumerateFiles("*.map.json").Where(f => IsSnapshotName(f.Name)).ToList()
            : new System.Collections.Generic.List<FileInfo>();
        if (!newerOnly)
        {
            string pattern = Path.GetFileName(path) + ".*.bak";
            files.AddRange(new DirectoryInfo(Path.GetDirectoryName(Path.GetFullPath(path))!)
                .EnumerateFiles(pattern).Where(f => IsSaveBackupName(f.Name, pattern)));
        }
        return files.Where(f => f.LastWriteTimeUtc > saved)
            .OrderByDescending(f => f.LastWriteTimeUtc).ThenByDescending(f => f.Name)
            .Select(f => f.FullName).ToArray();
    }

    public static MapFile? Choose(string path, uint zoneId, bool newerOnly)
    {
        foreach (string candidate in Candidates(path, newerOnly))
        {
            MapFile? map;
            try { map = MapIo.Load(candidate, out _); if (map == null || !Valid(map, zoneId)) continue; }
            catch (Exception ex) { Console.WriteLine("Recovery candidate rejected: " + ex.Message); continue; }
            var result = System.Windows.Forms.MessageBox.Show(
                "Open recovery version (Zone " + map.ZoneId + ")?\n" + candidate +
                "\nYes: open; No: next older version; Cancel: stop recovery.\nOriginal file will not be overwritten.",
                "Map recovery", System.Windows.Forms.MessageBoxButtons.YesNoCancel,
                System.Windows.Forms.MessageBoxIcon.Question, System.Windows.Forms.MessageBoxDefaultButton.Button2);
            if (result == System.Windows.Forms.DialogResult.Yes) return map;
            if (result == System.Windows.Forms.DialogResult.Cancel) break;
        }
        return null;
    }
}
