using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace Game.Tool;

/// <summary>Read-only local apphost observation. Never implies ownership or server readiness.</summary>
internal sealed class UnifiedPerformanceSampler
{
    internal sealed record ProcessSample(DateTimeOffset Time, string Role, int Pid, DateTime? StartedUtc, string Path, string Location,
        double? Cpu, double? WorkingMiB, double? PrivateMiB, string State);
    internal sealed record FrameSample(int Pid, string File, DateTime? FileWriteUtc, string State,
        double? Fps, double? Low1, double? P95, double? P99, double? Max, double? Over33, double? Skipped);
    internal sealed record Snapshot(DateTimeOffset At, ProcessSample[] Processes, FrameSample[] Frames, string[] Notes);
    private readonly string root;
    private readonly Dictionary<int, (DateTime Start, TimeSpan Cpu, long At)> baseline = new();
    private static readonly (string Name, string Role, string Area)[] Targets =
    {
        ("Game.AccountServer", "AccountServer", "GameServer"), ("Game.GatewayServer", "GatewayServer", "GameServer"),
        ("Game.ZoneServer", "ZoneServer", "GameServer"), ("Game.PatchServer", "PatchServer", "GameServer"),
        ("GameViewer.App", "GameViewer", "GameViewer"), ("GameTool", "GameTool", "GameTool")
    };
    private static readonly Regex FrameName = new(@"^frame-(?<stamp>\d{8}-\d{6}-\d{3})-(?<pid>\d+)\.log$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    internal UnifiedPerformanceSampler(string repositoryRoot) { root = Path.GetFullPath(repositoryRoot); }
    private static T? TryValue<T>(Func<T> read) where T : struct { try { return read(); } catch { return null; } }

    internal Snapshot Sample(CancellationToken token)
    {
        var rows = new List<ProcessSample>(); var notes = new List<string>(); var seen = new HashSet<int>();
        var at = DateTimeOffset.Now;
        foreach (var target in Targets)
        {
            token.ThrowIfCancellationRequested();
            Process[] processes;
            try { processes = Process.GetProcessesByName(target.Name); }
            catch (Exception ex) { notes.Add(target.Role + " 조회 실패: " + ex.Message); continue; }
            int count = 0;
            try
            {
                foreach (var p in processes)
                {
                    token.ThrowIfCancellationRequested();
                    if (++count > 64) { notes.Add(target.Role + " 관측 한도(64개)"); break; }
                    try
                    {
                        if (p.HasExited) continue;
                        int pid = p.Id; seen.Add(pid);
                        DateTime? start = TryValue(() => p.StartTime.ToUniversalTime());
                        string path = "";
                        try { path = p.MainModule?.FileName ?? ""; } catch { /* candidate only */ }
                        string location = "경로 미확인";
                        if (path.Length > 0)
                        {
                            string app = Path.Combine(root, target.Area);
                            var relative = Path.GetRelativePath(app, path);
                            bool sameArea = !Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
                            location = sameArea && Path.GetFileNameWithoutExtension(path).Equals(target.Name, StringComparison.OrdinalIgnoreCase)
                                ? "저장소 경로" : "다른 경로";
                        }
                        TimeSpan? cpuTime = TryValue(() => p.TotalProcessorTime);
                        double? cpu = null;
                        long stamp = Stopwatch.GetTimestamp();
                        if (start.HasValue && cpuTime.HasValue)
                        {
                            if (baseline.TryGetValue(pid, out var b) && b.Start == start.Value && cpuTime.Value >= b.Cpu)
                            {
                                double elapsed = (stamp - b.At) / (double)Stopwatch.Frequency;
                                if (elapsed >= 0.25) cpu = Math.Clamp((cpuTime.Value - b.Cpu).TotalSeconds / (elapsed * Environment.ProcessorCount) * 100, 0, 100);
                            }
                            baseline[pid] = (start.Value, cpuTime.Value, stamp);
                        }
                        else baseline.Remove(pid);
                        double? ws = TryValue(() => p.WorkingSet64 / 1048576.0), priv = TryValue(() => p.PrivateMemorySize64 / 1048576.0);
                        rows.Add(new(at, target.Role, pid, start, path, location, cpu, ws, priv,
                            cpu.HasValue ? "관측" : start.HasValue && cpuTime.HasValue ? "CPU 기준 샘플" : "CPU 확인 불가"));
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException) { notes.Add(target.Role + " 프로세스 읽기 실패: " + ex.Message); }
                }
            }
            finally { foreach (var p in processes) p.Dispose(); }
        }
        foreach (int pid in baseline.Keys.Where(id => !seen.Contains(id)).ToArray()) baseline.Remove(pid);
        var frames = ReadFrames(rows.Where(r => r.Role == "GameViewer").ToArray(), token, notes);
        return new(at, rows.ToArray(), frames, notes.ToArray());
    }

    private static FrameSample Empty(int pid, string status, string path = "", DateTime? write = null) =>
        new(pid, path, write, status, null, null, null, null, null, null, null);
    private static FrameSample[] ReadFrames(ProcessSample[] viewers, CancellationToken token, List<string> notes)
    {
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GameViewer", "Logs");
        if (viewers.Length == 0) return Array.Empty<FrameSample>();
        if (!Directory.Exists(dir)) return viewers.Select(v => Empty(v.Pid, "프레임 로그 폴더 없음")).ToArray();
        var result = new List<FrameSample>();
        try
        {
            var ids = viewers.Select(v => v.Pid).ToHashSet();
            var files = new List<(string Path, int Pid, DateTime Stamp, DateTime Write)>();
            int count = 0;
            foreach (string file in Directory.EnumerateFiles(dir, "frame-*.log"))
            {
                token.ThrowIfCancellationRequested();
                if (++count > 4096) { notes.Add("프레임 로그 탐색 한도(4096개): 결과 일부 누락 가능"); break; }
                var m = FrameName.Match(Path.GetFileName(file));
                if (!m.Success || !int.TryParse(m.Groups["pid"].Value, out int pid) || !ids.Contains(pid) ||
                    !DateTime.TryParseExact(m.Groups["stamp"].Value, "yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeLocal, out var logged)) continue;
                try
                {
                    var info = new FileInfo(file);
                    if ((info.Attributes & FileAttributes.ReparsePoint) == 0)
                        files.Add((file, pid, logged.ToUniversalTime(), info.LastWriteTimeUtc));
                }
                catch (IOException) { }
            }
            foreach (var viewer in viewers)
            {
                token.ThrowIfCancellationRequested();
                if (!viewer.StartedUtc.HasValue) { result.Add(Empty(viewer.Pid, "프로세스 시작 시각 미확인")); continue; }
                var f = files.Where(f => f.Pid == viewer.Pid && f.Stamp >= viewer.StartedUtc.Value.AddSeconds(-3) &&
                    f.Write >= viewer.StartedUtc.Value && f.Stamp <= DateTime.UtcNow.AddMinutes(1)).OrderByDescending(f => f.Write).FirstOrDefault();
                if (f.Path == null) { result.Add(Empty(viewer.Pid, "현재 PID/시작 시각에 대응하는 로그 없음")); continue; }
                try { result.Add(ReadTail(viewer.Pid, f.Path, f.Write, token)); }
                catch (Exception ex) when (ex is not OperationCanceledException) { result.Add(Empty(viewer.Pid, "로그 읽기 실패: " + ex.Message, f.Path, f.Write)); }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            notes.Add("프레임 로그 검색 실패: " + ex.Message);
            foreach (var v in viewers.Where(v => !result.Any(r => r.Pid == v.Pid))) result.Add(Empty(v.Pid, "로그 검색 실패"));
        }
        return result.ToArray();
    }
    private static FrameSample ReadTail(int pid, string path, DateTime write, CancellationToken token)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        long offset = Math.Max(0, stream.Length - 256 * 1024); stream.Position = offset;
        var bytes = new byte[256 * 1024]; int total = 0, n;
        while (total < bytes.Length && (n = stream.Read(bytes, total, bytes.Length - total)) > 0)
        { token.ThrowIfCancellationRequested(); total += n; }
        var lines = Encoding.UTF8.GetString(bytes, 0, total).Split('\n');
        // Ignore an incomplete first/last line; a partial PACING record is not a valid sample.
        int first = offset > 0 ? 1 : 0;
        int last = lines.Length - 2;
        for (int i = last; i >= first; i--)
        {
            token.ThrowIfCancellationRequested();
            if (!GameViewerFrameLogParser.TryParse(lines[i], out string kind, out var values) || kind != "PACING") continue;
            double? Get(string key) => values.TryGetValue(key, out var value) ? value : null;
            string state = DateTime.UtcNow - write > TimeSpan.FromSeconds(30) ? "오래된 로그 (최근 갱신 30초 초과)" : "최근 파일의 마지막 PACING (실시간 보장 아님)";
            return new FrameSample(pid, path, write, state, Get("fps"), Get("low1"), Get("p95Ms"), Get("p99Ms"), Get("maxMs"), Get("over33"), Get("skipped"));
        }
        return Empty(pid, "최근 256 KiB 내 완전한 PACING 기록 없음", path, write);
    }
}
