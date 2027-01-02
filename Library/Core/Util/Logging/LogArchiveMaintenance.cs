using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace Core.Util;

/// <summary>Conservative cleanup of locally owned, inactive logging sessions.</summary>
public static class LogArchiveMaintenance
{
    private static readonly Regex Run = new(@"\ARun-\d{8}-?\d{6}-?\d{3,7}-(?<pid>[1-9]\d*)\z", RegexOptions.CultureInvariant);
    private static readonly Regex Frame = new(@"\Aframe-\d{8}-\d{6}-\d{3}-(?<pid>[1-9]\d*)(?:_\d{4,})?\.log\z", RegexOptions.CultureInvariant);
    private sealed record Candidate(string Path, int Pid, long Bytes, DateTime Modified, bool Error);
    private const int MaxDirectories = 1024, MaxFiles = 20000;

    public static LogCleanupStatus CleanupFrames(string directory, string? fallback, int days, int maxTotalSizeMB) =>
        Sweep(directory, fallback, days, days, maxTotalSizeMB * 1048576L, true);

    internal static LogCleanupStatus CleanupRuns(string directory, string? fallback, int days, int errorDays, long limit) =>
        Sweep(directory, fallback, days, errorDays, limit, false);

    private static bool SafeLocalPath(string path)
    {
        string full = Path.GetFullPath(path);
        string? root = Path.GetPathRoot(full);
        if (root == null || root.StartsWith(@"\\", StringComparison.Ordinal) || new DriveInfo(root).DriveType != DriveType.Fixed)
            return false;
        for (string? current = full; current != null; current = Path.GetDirectoryName(current))
        {
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return false;
        }
        return true;
    }

    private static bool Inactive(int pid)
    {
        if (pid <= 0 || pid == Environment.ProcessId) return false;
        try { using var process = Process.GetProcessById(pid); return process.HasExited; }
        catch (ArgumentException) { return true; }
        catch { return false; }
    }

    private static LogCleanupStatus Sweep(string directory, string? fallback, int days, int errorDays, long limit, bool frames)
    {
        var now = DateTime.UtcNow;
        var files = new List<Candidate>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int failed = 0, deleted = 0, inspected = 0, dirs = 0;
        long total = 0;
        bool limited = false;
        var protectedRuns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!frames)
            foreach (string path in new[] { directory, fallback ?? directory })
                protectedRuns.Add(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)));
        foreach (string root in new[] { directory, fallback ?? directory }.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
                if (!Directory.Exists(full) || !SafeLocalPath(full)) continue;
                IEnumerable<string> candidates;
                if (frames) candidates = new[] { full };
                else
                {
                    // Never clean arbitrary legacy/custom directories. Only siblings of a known Run directory.
                    if (!Run.IsMatch(Path.GetFileName(full))) continue;
                    string? parent = Path.GetDirectoryName(full);
                    if (parent == null || !SafeLocalPath(parent)) continue;
                    candidates = Directory.EnumerateDirectories(parent, "Run-*", SearchOption.TopDirectoryOnly);
                }
                foreach (string dir in candidates)
                {
                    if (++dirs > MaxDirectories) { limited = true; break; }
                    try
                    {
                        var run = Run.Match(Path.GetFileName(dir));
                        if (!frames && !run.Success) continue;
                        if (!SafeLocalPath(dir)) continue;
                        foreach (string file in Directory.EnumerateFiles(dir, frames ? "frame-*.log" : "*.log", SearchOption.TopDirectoryOnly))
                        {
                            if (++inspected > MaxFiles) { limited = true; break; }
                            try
                            {
                                var match = frames ? Frame.Match(Path.GetFileName(file)) : run;
                                string? level = frames ? null : CoreLogFileName.GetLevel(Path.GetFileName(file));
                                if (!match.Success || (!frames && level == null) ||
                                    !int.TryParse(match.Groups["pid"].Value, out int pid) || !seen.Add(file) || !SafeLocalPath(file)) continue;
                                var info = new FileInfo(file);
                                files.Add(new(file, pid, info.Length, info.LastWriteTimeUtc, level == "ERROR"));
                                total += info.Length;
                            }
                            catch (Exception) { failed++; }
                        }
                    }
                    catch (Exception) { failed++; }
                    if (limited) break;
                }
            }
            catch (Exception) { failed++; }
            if (limited) break;
        }

        bool Remove(Candidate file)
        {
            // A one-day minimum protects fresh sessions even under quota pressure.
            if (now - file.Modified < TimeSpan.FromDays(1) || !Inactive(file.Pid) ||
                (!frames && protectedRuns.Contains(Path.GetDirectoryName(file.Path)!))) return false;
            try
            {
                if (!SafeLocalPath(file.Path)) return false;
                using (var probe = new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.None))
                    if (probe.Length != file.Bytes || File.GetLastWriteTimeUtc(file.Path) != file.Modified) return false;
                if (!Inactive(file.Pid) || !SafeLocalPath(file.Path) || File.GetLastWriteTimeUtc(file.Path) != file.Modified ||
                    new FileInfo(file.Path).Length != file.Bytes) return false;
                File.Delete(file.Path);
                total -= file.Bytes;
                deleted++;
                return true;
            }
            catch (Exception) { failed++; return false; }
        }
        var remaining = new List<Candidate>();
        foreach (var file in files)
        {
            int retain = file.Error ? errorDays : days;
            if (retain > 0 && (now - file.Modified).TotalDays >= retain && Remove(file)) continue;
            remaining.Add(file);
        }
        // Don't act on a partial inventory to satisfy a quota.
        if (!limited && failed == 0 && limit > 0)
            foreach (var file in remaining.OrderBy(f => f.Error).ThenBy(f => f.Modified))
            {
                if (total <= limit) break;
                Remove(file);
            }
        return new LogCleanupStatus(now, deleted, total, failed) { Limited = limited };
    }
}
