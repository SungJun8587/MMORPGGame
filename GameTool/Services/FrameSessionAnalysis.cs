using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace Game.Tool;

// Incremental byte cursor per segment; store aggregates rather than every parsed window.
internal sealed class FrameSessionAnalysis
{
    internal static readonly (string Kind, string[] Keys)[] Groups =
    {
        ("PACING", new[] { "fps", "low1", "p95Ms", "p99Ms", "maxMs", "tickAvgMs", "paintUpdateAvgMs", "queueAvgMs", "over20", "over33", "over50", "over250", "skipped", "uiAllocKiBPerSec", "gc0", "gc1", "gc2" }),
        ("NETWORK", new[] { "packets", "avgMs", "maxMs", "budgetHits", "peakQueue", "peakBytes", "remainingQueue", "remainingBytes", "connectionPeakQueue", "connectionPeakBytes" }),
        ("GPU", new[] { "samples", "modelBytes", "evictions", "trimMs", "readCalls", "readBytes", "readMs" })
    };
    private static readonly Regex Name = new(@"^(?<session>frame-\d{8}-\d{6}-\d{3}-\d+)(?:_(?<part>\d{4,}))?\.log$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    internal sealed record Metric(string Kind, string Key, long Count, double Sum, double Min, double Max);
    internal sealed record Snapshot(string File, int Segments, long Windows, Dictionary<string,long> Counts, Metric[] Metrics,
        Dictionary<string,double>? LatestPacing, long Oversized, bool Backlog, int Failures);
    private sealed class State
    {
        internal long Offset;
        internal DateTime Creation, Written;
        internal long Length;
        internal readonly Decoder Decoder = Encoding.UTF8.GetDecoder();
        internal readonly StringBuilder Pending = new();
        internal bool Skip;
        internal long Oversized;
        internal readonly Dictionary<string,long> Counts = new();
        internal readonly Dictionary<(string Kind,string Key),Metric> Metrics = new();
        internal Dictionary<string,double>? Latest;
    }
    private readonly Dictionary<string,State> states = new(StringComparer.OrdinalIgnoreCase);
    internal static string[] Files(string selected, CancellationToken token)
    {
        selected = Path.GetFullPath(selected);
        var match = Name.Match(Path.GetFileName(selected));
        if (!match.Success) return new[] { selected };
        string prefix = match.Groups["session"].Value;
        string dir = Path.GetDirectoryName(selected)!;
        LogStorageService.CheckNoLinks(dir);
        var files = new List<(string Path, long Part)>();
        foreach (string path in Directory.EnumerateFiles(dir, prefix + "*.log"))
        {
            token.ThrowIfCancellationRequested();
            var m = Name.Match(Path.GetFileName(path));
            if (!m.Success || !m.Groups["session"].Value.Equals(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) continue;
            long part = 0;
            if (m.Groups["part"].Success && !long.TryParse(m.Groups["part"].Value, out part)) continue;
            files.Add((path, part));
            if (files.Count > 1024) throw new IOException("세션 분할 파일 1024개 초과");
        }
        return files.OrderBy(x => x.Part).ThenBy(x => x.Path, StringComparer.OrdinalIgnoreCase).Select(x => x.Path).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal Snapshot Read(string file, CancellationToken token, long byteBudget = 64L * 1024 * 1024)
    {
        var paths = Files(file, token);
        if (paths.Length == 0) throw new IOException("세션 로그가 없습니다.");
        var keys = new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase);
        foreach (var key in states.Keys.Where(k => !keys.Contains(k)).ToArray()) states.Remove(key);
        byte[] bytes = new byte[32768]; char[] chars = new char[Encoding.UTF8.GetMaxCharCount(bytes.Length)];
        bool backlog = false; int failures = 0;
        var usable = new List<State>();
        foreach (string path in paths)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                LogStorageService.CheckNoLinks(Path.GetDirectoryName(path)!);
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new IOException("연결 파일 제외");
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var info = new FileInfo(path);
                long end = stream.Length;
                if (!states.TryGetValue(path, out var state) || state.Creation != info.CreationTimeUtc || state.Offset > end ||
                    (state.Offset == end && state.Length == end && state.Written != info.LastWriteTimeUtc))
                    states[path] = state = new State { Creation = info.CreationTimeUtc };
                state.Length = end; state.Written = info.LastWriteTimeUtc;
                stream.Position = state.Offset;
                while (state.Offset < end && byteBudget > 0)
                {
                    token.ThrowIfCancellationRequested();
                    int n = stream.Read(bytes, 0, (int)Math.Min(bytes.Length, Math.Min(end - state.Offset, byteBudget)));
                    if (n == 0) break;
                    int count = state.Decoder.GetChars(bytes, 0, n, chars, 0, false);
                    for (int i = 0; i < count; i++) Accept(state, chars[i]);
                    state.Offset += n; byteBudget -= n;
                }
                backlog |= state.Offset < end;
                usable.Add(state);
            }
            catch (IOException) { failures++; }
            catch (UnauthorizedAccessException) { failures++; }
        }
        var totals = new Dictionary<(string Kind,string Key),Metric>();
        var counts = new Dictionary<string,long>(); Dictionary<string,double>? latest = null;
        long oversized = 0;
        foreach (var state in usable)
        {
            oversized += state.Oversized;
            foreach (var pair in state.Counts) counts[pair.Key] = counts.GetValueOrDefault(pair.Key) + pair.Value;
            foreach (var pair in state.Metrics)
                totals[pair.Key] = totals.TryGetValue(pair.Key, out var m) ? Merge(m, pair.Value) : pair.Value;
            if (state.Latest != null) latest = state.Latest;
        }
        return new(file, paths.Length, counts.Values.Sum(), counts, totals.Values.ToArray(), latest, oversized, backlog, failures);
    }
    private static Metric Merge(Metric a, Metric b) => a with { Count = a.Count + b.Count, Sum = a.Sum + b.Sum, Min = Math.Min(a.Min, b.Min), Max = Math.Max(a.Max, b.Max) };
    private static void Accept(State state, char ch)
    {
        if (ch == '\n')
        {
            if (state.Skip) state.Oversized++;
            else if (GameViewerFrameLogParser.TryParse(state.Pending.ToString(), out var kind, out var values))
            {
                state.Counts[kind] = state.Counts.GetValueOrDefault(kind) + 1;
                foreach (var group in Groups)
                {
                    if (group.Kind != kind) continue;
                    foreach (string key in group.Keys)
                        if (values.TryGetValue(key, out double value))
                        {
                            var m = new Metric(kind, key, 1, value, value, value);
                            state.Metrics[(kind,key)] = state.Metrics.TryGetValue((kind,key), out var old) ? Merge(old,m) : m;
                        }
                }
                if (kind == "PACING") state.Latest = values.Where(x => Groups[0].Keys.Contains(x.Key, StringComparer.OrdinalIgnoreCase)).ToDictionary(x => x.Key, x => x.Value, StringComparer.OrdinalIgnoreCase);
            }
            state.Pending.Clear(); state.Skip = false;
        }
        else if (!state.Skip)
        {
            if (state.Pending.Length < LogStreamAnalysis.MaxLineChars) state.Pending.Append(ch);
            else { state.Pending.Clear(); state.Skip = true; }
        }
    }
}
