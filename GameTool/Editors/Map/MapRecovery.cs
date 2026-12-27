using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using Game.MapCore;

namespace Game.MapEditor;

internal static class MapRecovery
{
    private const int KeepCount = 30;
    private const long KeepBytes = 512L * 1024 * 1024;

    private static string Folder(string path) => Path.GetFullPath(path) + ".recovery";

    public static void SaveAtomic(string path, MapFile map)
    {
        // Reject malformed in-memory maps before creating a temporary file.
        if (!Valid(map, map.ZoneId))
            throw new IOException("Map save rejected: invalid map dimensions or tile arrays.");
        path = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp.map.json";
        try
        {
            if (!MapIo.Save(temp, map, out string error)) throw new IOException(error);
            if (MapIo.Load(temp, out string readError) is not MapFile check || !Valid(check, map.ZoneId))
                throw new IOException("Saved map validation failed: " + readError);
            // A structurally valid map can still be incomplete after serialization.
            // Never replace the original when object or spawn records were lost.
            if (check.Width != map.Width || check.Height != map.Height ||
                check.Objects.Count != map.Objects.Count || check.Spawns.Count != map.Spawns.Count ||
                !check.Tiles.SequenceEqual(map.Tiles) || !check.Blocked.SequenceEqual(map.Blocked))
                throw new IOException("Saved map validation failed: map tile, collision, or record count mismatch.");
            // Compare the persisted contents of each object and spawn, not only their counts.
            // Serializing both sides with the same options avoids relying on reference equality
            // and catches dropped/altered properties before the original file is replaced.
            if (!SameRecords(map.Objects, check.Objects) || !SameRecords(map.Spawns, check.Spawns))
                throw new IOException("Saved map validation failed: object or spawn contents changed.");
            // Ensure the validated temporary file reaches the storage device before
            // committing it as the map. File.Replace preserves the original on failure.
            using (var stream = new FileStream(temp, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                stream.Flush(flushToDisk: true);
            if (File.Exists(path)) File.Replace(temp, path, path + "." + Guid.NewGuid().ToString("N") + ".bak");
            else File.Move(temp, path);
        }
        finally { try { if (File.Exists(temp)) File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
        // Retention is best effort. Once the map has been committed, a cleanup
        // failure must not be reported as a failed save to the editor.
        try
        {
            Prune(Path.GetDirectoryName(path)!, Path.GetFileName(path) + ".*.bak", 10);
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException ||
                                   ex is ArgumentException || ex is System.Security.SecurityException)
        {
            Console.Error.WriteLine("Map backup cleanup skipped: " + ex.Message);
        }
    }

    private static bool SameRecords<T>(System.Collections.Generic.IEnumerable<T> expected,
        System.Collections.Generic.IEnumerable<T> actual)
    {
        using JsonDocument left = JsonDocument.Parse(JsonSerializer.Serialize(expected));
        using JsonDocument right = JsonDocument.Parse(JsonSerializer.Serialize(actual));
        return JsonStructurallyEqual(left.RootElement, right.RootElement);
    }

    private static bool JsonStructurallyEqual(JsonElement left, JsonElement right)
    {
        if (left.ValueKind != right.ValueKind) return false;
        switch (left.ValueKind)
        {
            case JsonValueKind.Object:
                var leftProperties = left.EnumerateObject().ToArray();
                var rightProperties = right.EnumerateObject().ToArray();
                if (leftProperties.Length != rightProperties.Length) return false;
                foreach (var property in leftProperties)
                {
                    if (!right.TryGetProperty(property.Name, out var value) ||
                        !JsonStructurallyEqual(property.Value, value)) return false;
                }
                return true;
            case JsonValueKind.Array:
                var leftItems = left.EnumerateArray().ToArray();
                var rightItems = right.EnumerateArray().ToArray();
                return leftItems.Length == rightItems.Length &&
                    leftItems.Zip(rightItems, (a, b) => JsonStructurallyEqual(a, b)).All(equal => equal);
            case JsonValueKind.String:
                return left.GetString() == right.GetString();
            case JsonValueKind.Number:
                return left.GetRawText() == right.GetRawText();
            default:
                return left.GetRawText() == right.GetRawText();
        }
    }

    public static void Snapshot(string path, MapFile map)
    {
        if (!Valid(map, map.ZoneId))
            throw new IOException("Recovery snapshot rejected: invalid map dimensions or tile arrays.");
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
            // FileInfo.LastWriteTimeUtc and Length can fail independently for
            // individual files. Resolve metadata before sorting so one damaged
            // candidate does not abort pruning of every other backup.
            var candidates = new System.Collections.Generic.List<(FileInfo File, DateTime Modified, long Length)>();
            foreach (FileInfo file in new DirectoryInfo(folder).EnumerateFiles(pattern))
            {
                try
                {
                    if (file.Name.EndsWith(".tmp.map.json", StringComparison.OrdinalIgnoreCase) ||
                        (pattern == "*.map.json" ? !IsSnapshotName(file.Name) : !IsSaveBackupName(file.Name, pattern)))
                        continue;
                    file.Refresh();
                    if (!file.Exists) continue;
                    candidates.Add((file, file.LastWriteTimeUtc, file.Length));
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            long bytes = 0;
            int retained = 0;
            foreach (var candidate in candidates.OrderByDescending(c => c.Modified).ThenByDescending(c => c.File.Name))
            {
                try
                {
                    bool keep = retained == 0 ||
                        (retained < count && candidate.Length <= KeepBytes - bytes);
                    if (keep)
                    {
                        bytes += candidate.Length;
                        retained++;
                    }
                    else
                    {
                        candidate.File.Delete();
                    }
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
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
            && map.Objects != null && map.Spawns != null
            && map.Tiles.LongLength == cells && map.Blocked.LongLength == cells;
    }

    // Enumerating a damaged or inaccessible recovery folder must not prevent opening the map.
    // Bound the number of snapshots loaded by the picker to avoid large startup stalls.
    private const int MaxRecoveryCandidates = 60;

    public static string[] Candidates(string path, bool newerOnly)
    {
        try
        {
            path = Path.GetFullPath(path);
            string folder = Folder(path);
            // Failure to read the original map's timestamp must not hide valid
            // recovery snapshots. Treat an unreadable timestamp as unknown.
            DateTime saved = DateTime.MinValue;
            if (newerOnly)
            {
                try
                {
                    if (File.Exists(path)) saved = File.GetLastWriteTimeUtc(path);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            var files = new System.Collections.Generic.List<(string Path, DateTime Modified, string Name)>();

            // Metadata for a single deleted or inaccessible candidate must not
            // hide the remaining recovery files. Directory enumeration itself
            // can still fail, in which case the other directory is considered.
            void Collect(string directory, string pattern, Func<string, bool> matches)
            {
                try
                {
                    if (!Directory.Exists(directory)) return;
                    foreach (string candidate in Directory.EnumerateFiles(directory, pattern))
                    {
                        try
                        {
                            string fileName = Path.GetFileName(candidate);
                            if (!matches(fileName)) continue;
                            DateTime modified = File.GetLastWriteTimeUtc(candidate);
                            if (!File.Exists(candidate) || modified <= saved) continue;
                            files.Add((candidate, modified, fileName));
                        }
                        catch (IOException) { }
                        catch (UnauthorizedAccessException) { }
                    }
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }

            Collect(folder, "*.map.json", IsSnapshotName);
            if (!newerOnly)
            {
                string pattern = Path.GetFileName(path) + ".*.bak";
                Collect(Path.GetDirectoryName(path)!, pattern, n => IsSaveBackupName(n, pattern));
            }
            return files.OrderByDescending(f => f.Modified).ThenByDescending(f => f.Name)
                .Take(MaxRecoveryCandidates).Select(f => f.Path).ToArray();
        }
        catch (IOException) { return Array.Empty<string>(); }
        catch (UnauthorizedAccessException) { return Array.Empty<string>(); }
        catch (ArgumentException) { return Array.Empty<string>(); }
    }

    public static MapFile? Choose(string path, uint zoneId, bool newerOnly)
    {
        return RecoveryPicker.Show(path, zoneId, Candidates(path, newerOnly));
    }
}
