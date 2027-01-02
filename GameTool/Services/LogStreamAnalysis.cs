using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace Game.Tool;

// Bounded memory even for a corrupt, multi-gigabyte line. Cancellation is checked per block.
internal static class LogStreamAnalysis
{
    internal const int MaxLineChars = 65536;
    internal const long SearchCharBudget = 512L * 1024 * 1024;
    internal sealed class Budget
    {
        internal long Remaining;
        internal int LongLines;
        internal bool Limited;
        internal Budget(long chars) { Remaining = chars; }
    }
    internal sealed record Line(long Number, string Text);
    internal static IEnumerable<Line> ReadLines(TextReader reader, Budget budget, CancellationToken token, bool includeFinal = true)
    {
        char[] block = new char[8192];
        var line = new StringBuilder();
        bool oversized = false;
        long number = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (budget.Remaining <= 0) { budget.Limited = true; yield break; }
            int n = reader.Read(block, 0, (int)Math.Min(block.Length, budget.Remaining));
            if (n == 0) break;
            budget.Remaining -= n;
            for (int i = 0; i < n; i++)
            {
                char c = block[i];
                if (c == '\n')
                {
                    number++;
                    if (!oversized) yield return new(number, line.ToString().TrimEnd('\r').TrimStart('\uFEFF'));
                    else budget.LongLines++;
                    line.Clear(); oversized = false;
                }
                else if (!oversized)
                {
                    if (line.Length < MaxLineChars) line.Append(c);
                    else { line.Clear(); oversized = true; }
                }
            }
        }
        if (oversized) budget.LongLines++;
        else if (includeFinal && line.Length > 0) yield return new(++number, line.ToString().TrimEnd('\r').TrimStart('\uFEFF'));
    }

    internal static StreamReader Open(string path)
    {
        LogStorageService.CheckNoLinks(Path.GetDirectoryName(Path.GetFullPath(path))!);
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new IOException("연결 파일 제외");
        return new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete), Encoding.UTF8, true, 32768);
    }

    internal static readonly string[] Sources = { "AccountServer", "GatewayServer", "ZoneServer", "PatchServer", "GameViewer", "GameTool", "GameServer", "기타" };
    private static readonly Regex Stamp = new(@"^\s*\[?(?<stamp>\d{4}-\d{2}-\d{2}[ T]\d{2}:\d{2}:\d{2}(?:[.,]\d{1,7})?(?:Z|[+-]\d{2}:\d{2})?)", RegexOptions.CultureInvariant);
    // Retain the historical non-managed numeric-prefix display heuristic only for reads.
    private static readonly Regex LegacyDisplayLevel = new(@"^\d+_(ERROR|WARNING|INFO|DEBUG|TRACE)\d", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex TextLevel = new(@"(?:^|\[|\s)(ERROR|WARN(?:ING)?|INFO|DEBUG|TRACE|FATAL)(?:\]|:|\s|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static string Source(string path)
    {
        if (Path.GetFileName(path).StartsWith("frame-", StringComparison.OrdinalIgnoreCase)) return "GameViewer";
        // Match whole path components; role suffixes are used in launcher files.
        var parts = path.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries);
        foreach (string name in Sources)
            foreach (string part in parts)
                if (part.Equals(name, StringComparison.OrdinalIgnoreCase) ||
                    part.StartsWith(name + "-", StringComparison.OrdinalIgnoreCase) ||
                    part.EndsWith("." + name + ".log", StringComparison.OrdinalIgnoreCase)) return name;
        return "기타";
    }
    internal static string Level(string path, string line)
    {
        string name = Path.GetFileName(path);
        string? level = global::Core.Util.CoreLogFileName.GetLevel(name, ignoreCase: true);
        if (level != null) return level;
        var m = LegacyDisplayLevel.Match(name);
        if (!m.Success) m = TextLevel.Match(line);
        return m.Success ? m.Groups[1].Value.ToUpperInvariant() switch { "WARN" => "WARNING", "FATAL" => "ERROR", var v => v } : "기타";
    }
    internal static DateTime? LocalTime(string line)
    {
        var m = Stamp.Match(line);
        return m.Success && DateTimeOffset.TryParse(m.Groups["stamp"].Value.Replace(',', '.'), CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var t) ? t.LocalDateTime : null;
    }

    internal sealed record Filter(string Term, string Source, string Level, DateTime? From, DateTime? Through);
    internal static bool Matches(Filter f, string path, string line)
    {
        if (f.Term.Length != 0 && !line.Contains(f.Term, StringComparison.OrdinalIgnoreCase)) return false;
        if (f.Source != "전체" && Source(path) != f.Source) return false;
        if (f.Level != "전체" && Level(path, line) != f.Level) return false;
        if (f.From.HasValue || f.Through.HasValue)
        {
            var time = LocalTime(line);
            if (!time.HasValue || (f.From.HasValue && time.Value < f.From.Value) ||
                (f.Through.HasValue && time.Value.Date > f.Through.Value.Date)) return false;
        }
        return true;
    }
}
