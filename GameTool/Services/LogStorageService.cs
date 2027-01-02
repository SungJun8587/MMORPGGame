using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Text.RegularExpressions;

namespace Game.Tool;

internal static class LogStorageService
{
    internal sealed record Entry(string Path, long Bytes, DateTime Modified, bool Candidate);
    internal sealed record ScanResult(Entry[] Files, long Bytes, bool Limited, int Skipped) { internal int Inspected { get; init; } }
    private static readonly Regex Run = new(@"^Run-\d{8}-?\d{6}(?:-?\d{3,7})-\d+$", RegexOptions.CultureInvariant);
    private static readonly Regex Frame = new(@"^frame-\d{8}-\d{6}-\d{3}-(\d+)(?:_\d{4,})?\.log$", RegexOptions.CultureInvariant);
    internal static void CheckNoLinks(string path)
    {
        for (var dir = new DirectoryInfo(Path.GetFullPath(path)); dir != null; dir = dir.Parent)
            if (dir.Exists && (dir.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("연결 경로는 지원하지 않습니다: " + dir.FullName);
    }
    private static bool ExistsProcess(int pid)
    {
        try { using var process = Process.GetProcessById(pid); return !process.HasExited; }
        catch (ArgumentException) { return false; }
        catch { return true; }
    }
    internal static bool Eligible(FileInfo file, int normalDays, int errorDays)
    {
        int days = global::Core.Util.CoreLogFileName.GetLevel(file.Name) == "ERROR" ? errorDays : normalDays;
        if (days <= 0 || file.LastWriteTimeUtc > DateTime.UtcNow.AddDays(-Math.Min(days, 36500)) ||
            file.LastWriteTimeUtc > DateTime.UtcNow.AddDays(-1) || (file.Attributes & FileAttributes.ReparsePoint) != 0) return false;
        return InactiveManagedName(file.FullName);
    }
    internal static bool InactiveManagedName(string path)
    {
        string parent = Path.GetFileName(Path.GetDirectoryName(path)!);
        string name = Path.GetFileName(path);
        var frame = Frame.Match(name);
        string pidText;
        if (global::Core.Util.CoreLogFileName.GetLevel(name) != null && Run.IsMatch(parent)) pidText = parent[(parent.LastIndexOf('-') + 1)..];
        else if (frame.Success) pidText = frame.Groups[1].Value;
        else return false;
        return int.TryParse(pidText, out int pid) && pid > 0 && !ExistsProcess(pid);
    }
    internal static ScanResult Scan(string root, int normalDays, int errorDays, CancellationToken token = default, int maxFiles = 5000)
    {
        token.ThrowIfCancellationRequested();
        CheckNoLinks(root);
        var result = new List<Entry>();
        var pending = new Stack<string>(); pending.Push(root);
        long bytes = 0; int dirs = 0, skipped = 0, inspected = 0; bool limited = false;
        maxFiles = Math.Clamp(maxFiles, 1, 5000);
        var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false };
        while (pending.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            if (++dirs > 1000 || inspected >= maxFiles) { limited = true; break; }
            string dir = pending.Pop();
            if (!Directory.Exists(dir)) continue;
            try
            {
                CheckNoLinks(dir);
                foreach (var path in Directory.EnumerateFiles(dir, "*.log", options))
                {
                    token.ThrowIfCancellationRequested();
                    if (inspected >= maxFiles) { limited = true; break; }
                    inspected++;
                    var info = new FileInfo(path);
                    try { var size = info.Length; result.Add(new(path, size, info.LastWriteTimeUtc, Eligible(info, normalDays, errorDays))); bytes += size; }
                    catch (IOException) { skipped++; }
                    catch (UnauthorizedAccessException) { skipped++; }
                }
                if (inspected >= maxFiles) { limited = true; break; }
                foreach (var child in Directory.EnumerateDirectories(dir, "*", options))
                {
                    token.ThrowIfCancellationRequested();
                    if (Path.GetFileName(child).Equals("_LG09_Quarantine", StringComparison.OrdinalIgnoreCase)) continue;
                    if (pending.Count >= 1000) { limited = true; break; }
                    pending.Push(child);
                }
            }
            catch (IOException) { skipped++; }
            catch (UnauthorizedAccessException) { skipped++; }
        }
        return new(result.OrderByDescending(x => x.Modified).ToArray(), bytes, limited, skipped) { Inspected = inspected };
    }
    internal static string Restore(string root, string source)
    {
        root = Path.GetFullPath(root);
        if (Path.GetPathRoot(root)!.StartsWith(@"\\", StringComparison.Ordinal) || new DriveInfo(Path.GetPathRoot(root)!).DriveType != DriveType.Fixed) throw new IOException("로컬 고정 디스크만 지원합니다.");
        string quarantine = Path.Combine(root, "_LG09_Quarantine");
        source = Path.GetFullPath(source);
        string relative = Path.GetRelativePath(quarantine, source);
        string[] parts = relative.Split(Path.DirectorySeparatorChar);
        if (Path.IsPathRooted(relative) || parts.Length < 2 || !Guid.TryParseExact(parts[0], "N", out _) || parts.Any(p => p == ".." || p == "." || p.Contains(':') || p.Equals("_LG09_Quarantine", StringComparison.OrdinalIgnoreCase))) throw new IOException("격리 범위 외부 파일");
        CheckNoLinks(Path.GetDirectoryName(source)!);
        if (!source.EndsWith(".log", StringComparison.OrdinalIgnoreCase) || (File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0) throw new IOException("지원하지 않는 파일");
        string destination = Path.Combine(root, Path.Combine(parts.Skip(1).ToArray()));
        CheckNoLinks(Path.GetDirectoryName(destination)!);
        if (File.Exists(destination)) throw new IOException("원본 위치에 파일이 이미 존재합니다.");
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        using (var stream = new FileStream(source, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
        File.Move(source, destination, false);
        return destination;
    }
    // Move only reviewed, unchanged files from an inactive run. Never permanently delete.
    internal static string Quarantine(string root, Entry entry, int normalDays, int errorDays)
    {
        if (new DriveInfo(Path.GetPathRoot(Path.GetFullPath(root))!).DriveType != DriveType.Fixed)
            throw new IOException("정리는 로컬 고정 디스크에서만 가능합니다.");
        string path = Path.GetFullPath(entry.Path);
        string relative = Path.GetRelativePath(Path.GetFullPath(root), path);
        if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar) ||
            relative.Split(Path.DirectorySeparatorChar).Contains("_LG09_Quarantine", StringComparer.OrdinalIgnoreCase))
            throw new IOException("관리 범위 외부 파일");
        CheckNoLinks(Path.GetDirectoryName(path)!);
        var info = new FileInfo(path);
        if (!entry.Candidate || !Eligible(info, normalDays, errorDays) || info.Length != entry.Bytes || info.LastWriteTimeUtc != entry.Modified)
            throw new IOException("로그가 변경되었거나 사용 중입니다.");
        string destination = Path.Combine(root, "_LG09_Quarantine", Guid.NewGuid().ToString("N"), relative);
        CheckNoLinks(Path.GetDirectoryName(destination)!);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        // On Windows the exclusive open rejects existing readers and writers. PID and age
        // checks also exclude active runs. A closed historical run is never reused.
        using (var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            if (file.Length != entry.Bytes || File.GetLastWriteTimeUtc(path) != entry.Modified) throw new IOException("로그 변경 감지");
        }
        File.Move(path, destination);
        return destination;
    }
}
