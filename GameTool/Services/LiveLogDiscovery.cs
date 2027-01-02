using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace Game.Tool;

internal static class LiveLogDiscovery
{
    internal static string[] Find(string repository, CancellationToken token, int limit, bool roleBalanced)
    {
        var found = new Dictionary<string,DateTime>(StringComparer.OrdinalIgnoreCase);
        var folders = UnifiedLogPaths.ConfiguredSources(repository).Select(s => (s.Directory, s.Recursive, s.Pattern)).Concat(
            new[] { "Runtime", "Execution", "Error", "Build" }.SelectMany(c => ToolLogPaths.CategoryFolders(c).Select(d => (d, true, "*.log"))));
        // Traversal is bounded per root and globally; quarantine directories are not descended into.
        int inspected = 0;
        foreach (var (dir, recursive, pattern) in folders.Distinct())
        {
            token.ThrowIfCancellationRequested();
            if (inspected >= 12000 || found.Count >= 12000) break;
            try
            {
                LogStorageService.CheckNoLinks(dir);
                if (!Directory.Exists(dir)) continue;
                if (dir.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(x => x.Equals("_LG09_Quarantine", StringComparison.OrdinalIgnoreCase))) continue;
                if (recursive)
                {
                    var scan = LogStorageService.Scan(dir, 0, 0, token, Math.Min(5000, 12000 - inspected));
                    inspected += scan.Inspected;
                    foreach (var file in scan.Files)
                    {
                        token.ThrowIfCancellationRequested();
                        found.TryAdd(file.Path, file.Modified);
                    }
                }
                else
                {
                    var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true };
                    foreach (string path in Directory.EnumerateFiles(dir, pattern, options))
                    {
                        token.ThrowIfCancellationRequested();
                        if (++inspected > 12000) break;
                        found.TryAdd(path, File.GetLastWriteTimeUtc(path));
                    }
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        var sorted = found.OrderByDescending(p => p.Value).ThenBy(p => p.Key, StringComparer.OrdinalIgnoreCase);
        return (roleBalanced ? sorted.GroupBy(p => LogStreamAnalysis.Source(p.Key)).SelectMany(g => g.Take(12)).OrderByDescending(p => p.Value) : sorted)
            .Take(limit).Select(p => p.Key).ToArray();
    }
}
