using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;

namespace Game.Tool;

/// <summary>Bounded, read-only incident indexing. No log absence is classified as healthy.</summary>
internal static class IncidentAnalysisService
{
    internal sealed record Source(string Category, string Directory, bool Recursive, string Pattern, string Format = "text");
    internal sealed record FileSource(string Category, string Path, string Format);
    internal sealed record Incident(string Category, string Level, string Code, string Message, string Path, DateTimeOffset Time, bool FileTime);
    internal sealed record ScanResult(IReadOnlyList<Incident> Entries, IReadOnlyList<string> Notes, int FilesRead, int FilesSkipped);
    private const int TailBytes = 512 * 1024, MaxFilesPerSource = 60, MaxEntries = 10000;
    private static readonly Regex Stamp = new(@"^\s*\[?(?<time>\d{4}-\d{2}-\d{2}[T ]\d{2}:\d{2}:\d{2}(?:\.\d{1,7})?(?:Z|[+-]\d{2}:\d{2})?)\]?\s*", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex Compiler = new(@"(?:\b(error|warning)\b|오류|경고)\s+(?<code>[A-Za-z]{1,8}\d{3,6})\s*:", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex ErrorMarker = new(@"^\s*(?:\[\d{2}:\d{2}:\d{2}\s+(?:ERR|ERROR|FTL|FATAL)\]|\[(?:ERR|ERROR|FATAL|CRITICAL|오류|실패)\]|(?:ERROR|ERR|FATAL|CRITICAL|오류|실패|fail(?:ed)?)(?:\s*:|\s*\[|\s+\d)|Unhandled exception\b|(?:[A-Za-z_]\w*\.)*[A-Za-z_]\w*Exception\s*:)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex WarnMarker = new(@"^\s*(?:\[\d{2}:\d{2}:\d{2}\s+(?:WRN|WARN|WARNING)\]|\[(?:WARN|WARNING|경고)\]|(?:WARN|WARNING|경고)(?:\s*:|\s*\[|\s+\d))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex ExitCode = new(@"^\[END\]\s+exit=(?<code>-?\d+)(?:,|\s|$)", RegexOptions.IgnoreCase);
    private static readonly Regex Secret = new(@"(?i)\b(password|passwd|pwd|authsecret|secret|api[_-]?key|access[_-]?token|refresh[_-]?token|token)""?\s*[:=]\s*(?:""[^""\r\n]*""|'[^\r\n']*'|[^\s;,]+)", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex Bearer = new(@"(?i)\bBearer\s+[A-Za-z0-9._~+/=-]+", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal static string Redact(string text)
    {
        // Best-effort basic masking; arbitrary stack traces can still contain private data.
        string bounded = text.Length > 4096 ? text[..4096] + " …" : text;
        return Bearer.Replace(Secret.Replace(bounded, "$1=[가림]"), "Bearer [가림]");
    }

    internal static Source[] Sources(string root)
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string tool = Path.Combine(local, "MMORPGGame", "GameTool");
        var result = new List<Source>
        {
            new("서버", Path.Combine(root, "GameServer", "Logs"), true, "*.log"),
            new("서버", Path.Combine(root, "GameServer", "Bin", "Release", "Logs"), true, "*.log"),
            new("서버", Path.Combine(root, "GameServer", "Bin", "Debug", "Logs"), true, "*.log"),
            new("서버", Path.Combine(root, "GameServer", ".server-process"), false, "*.log"),
            new("서버 장애", Path.Combine(tool, "CrashReports"), false, "*.json", "crash"),
            new("서버 종료", Path.Combine(tool, "ShutdownHistory"), false, "*.json", "shutdown"),
            new("클라이언트", Path.Combine(local, "GameViewer", "Logs"), false, "*.log"),
            new("GameTool", ToolLogPaths.Error, false, "*.log"),
            new("GameTool 런타임", ToolLogPaths.Folder("Runtime"), true, "*.log"),
            new("GameTool 빌드", ToolLogPaths.Folder("Build"), false, "*.log"),
            new("빌드·테스트", ToolLogPaths.Execution, false, "*.log")
        };
        foreach (string role in new[] { "AccountServer", "GatewayServer", "PatchServer", "ZoneServer" })
            result.Add(new("서버", Path.Combine(root, "GameServer", role, "Logs"), true, "*.log"));
        foreach (string category in new[] { "Error", "Runtime", "Build", "Execution" })
            foreach (string folder in ToolLogPaths.CategoryFolders(category))
                result.Add(new("GameTool " + category, folder, category is "Runtime" or "Build", "*.log"));
        result.AddRange(UnifiedLogPaths.ConfiguredSources(root));
        return result.DistinctBy(s => (s.Directory.ToUpperInvariant(), s.Pattern)).ToArray();
    }

    private static FileSource[] Enumerate(Source source, CancellationToken token, List<string> notes)
    {
        if (!Directory.Exists(source.Directory)) { notes.Add(source.Category + " | 폴더 없음: " + source.Directory); return Array.Empty<FileSource>(); }
        if ((File.GetAttributes(source.Directory) & FileAttributes.ReparsePoint) != 0) { notes.Add("연결 폴더 미탐색: " + source.Directory); return Array.Empty<FileSource>(); }
        var options = new EnumerationOptions { RecurseSubdirectories = false, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false, MatchCasing = MatchCasing.CaseInsensitive };
        var files = new List<(string Path, DateTime Modified)>();
        var pending = new Stack<string>(); pending.Push(source.Directory);
        int dirs = 0; bool limited = false;
        while (pending.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            if (++dirs > 2000 || files.Count >= 10000) { limited = true; break; }
            string directory = pending.Pop();
            try
            {
                foreach (string path in Directory.EnumerateFiles(directory, source.Pattern, options))
                {
                    token.ThrowIfCancellationRequested();
                    if (source.Format == "crash" && Path.GetFileName(path).Equals("restart-holds.json", StringComparison.OrdinalIgnoreCase)) continue;
                    files.Add((path, File.GetLastWriteTimeUtc(path)));
                    if (files.Count >= 10000) { limited = true; break; }
                }
                if (source.Recursive)
                    foreach (string child in Directory.EnumerateDirectories(directory, "*", options))
                    { if (Path.GetFileName(child).Equals("_LG09_Quarantine", StringComparison.OrdinalIgnoreCase)) continue; if (pending.Count >= 2000) { limited = true; break; } pending.Push(child); }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { notes.Add("탐색 실패: " + directory + " | " + ex.Message); }
        }
        if (limited || files.Count > MaxFilesPerSource) notes.Add($"{source.Category} | 검색 제한: {source.Directory} (발견 {files.Count}, 최신 최대 {MaxFilesPerSource}개)");
        if (files.Count == 0) notes.Add(source.Category + " | 로그 없음: " + source.Directory);
        return files.OrderByDescending(f => f.Modified).Take(MaxFilesPerSource).Select(f => new FileSource(source.Category, f.Path, source.Format)).ToArray();
    }

    internal static ScanResult Scan(string root, IEnumerable<string> extra, CancellationToken token)
    {
        var notes = new List<string>();
        var sources = new Dictionary<string, FileSource>(StringComparer.OrdinalIgnoreCase);
        foreach (var source in Sources(root))
        {
            token.ThrowIfCancellationRequested();
            try { foreach (var file in Enumerate(source, token, notes)) sources.TryAdd(file.Path, file); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { notes.Add(source.Directory + " | 조회 실패: " + ex.Message); }
        }
        foreach (string file in extra.Take(60))
        {
            string path = Path.GetFullPath(file);
            if (Path.GetExtension(path).Equals(".log", StringComparison.OrdinalIgnoreCase) || Path.GetExtension(path).Equals(".txt", StringComparison.OrdinalIgnoreCase))
                sources.TryAdd(path, new("직접 선택", path, "text"));
        }

        var entries = new List<Incident>(); int read = 0, skipped = 0, tails = 0;
        DateTime SortTime(FileSource source) { try { return File.GetLastWriteTimeUtc(source.Path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return DateTime.MinValue; } }
        var ordered = sources.Values.OrderByDescending(SortTime).ToArray();
        foreach (var file in ordered)
        {
            token.ThrowIfCancellationRequested();
            if (read + skipped >= 300 || entries.Count >= MaxEntries) { notes.Add("전체 처리 제한 도달: 최대 300파일 / 10,000개 이벤트"); break; }
            try
            {
                if ((File.GetAttributes(file.Path) & FileAttributes.ReparsePoint) != 0) { skipped++; notes.Add("연결 파일 제외: " + file.Path); continue; }
                var modified = new DateTimeOffset(File.GetLastWriteTimeUtc(file.Path), TimeSpan.Zero);
                if (file.Format != "text")
                {
                    using var stream = new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    if (stream.Length > 256 * 1024) { skipped++; notes.Add("보고서 크기 제한: " + file.Path); continue; }
                    using var doc = JsonDocument.Parse(stream);
                    var incident = FromReport(file, doc.RootElement, modified);
                    if (incident != null) entries.Add(incident);
                    read++; continue;
                }
                string content = ReadTail(file.Path, out bool truncated);
                if (truncated) tails++;
                bool found = false;
                foreach (string line in content.Split('\n'))
                {
                    token.ThrowIfCancellationRequested();
                    if (entries.Count >= MaxEntries) { notes.Add("이벤트 제한 도달 (일부 로그 미분석)"); break; }
                    var incident = ParseLine(file, line, modified);
                    if (incident != null) { entries.Add(incident); found = true; }
                }
                if (!found && file.Path.EndsWith(".error.log", StringComparison.OrdinalIgnoreCase) && entries.Count < MaxEntries)
                    entries.Add(new(file.Category, "확인", "ERROR_FILE", "오류 로그 파일 발견 (명시적 오류 줄 미분류)", file.Path, modified, true));
                read++;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            { skipped++; notes.Add("읽기 실패: " + file.Path + " | " + ex.Message); }
        }
        if (tails > 0) notes.Add($"대용량 로그 {tails}개는 파일 끝 {TailBytes / 1024}KiB만 검사 (앞부분 미분석).");
        notes.Add("로그 미생성/미분류/미탐색은 정상 동작의 증거가 아닙니다. 파일시각은 사건 발생시각이 아닙니다.");
        return new(entries.OrderByDescending(e => e.Time).ToArray(), notes, read, skipped);
    }

    private static string ReadTail(string path, out bool truncated)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        long length = stream.Length; int count = (int)Math.Min(length, TailBytes);
        truncated = length > count;
        stream.Seek(length - count, SeekOrigin.Begin);
        byte[] bytes = new byte[count]; int read = 0;
        while (read < count) { int n = stream.Read(bytes, read, count - read); if (n == 0) break; read += n; }
        string text = Encoding.UTF8.GetString(bytes, 0, read).TrimStart('\uFEFF');
        if (truncated) { int newline = text.IndexOf('\n'); return newline < 0 ? "" : text[(newline + 1)..]; }
        return text;
    }

    internal static Incident? ParseLine(FileSource file, string original, DateTimeOffset modified)
    {
        if (string.IsNullOrWhiteSpace(original)) return null;
        string line = original.Trim();
        if (line.Length > 8192) line = line[..8192];
        var match = Stamp.Match(line);
        bool fileTime = true; DateTimeOffset time = modified;
        if (match.Success && DateTimeOffset.TryParse(match.Groups["time"].Value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var parsed))
        { time = parsed; fileTime = false; line = line[match.Length..].TrimStart(); }
        if (line.StartsWith("# ", StringComparison.Ordinal)) line = line[2..];
        // Tool runner marks stderr with [ERR], but stderr alone is not proof of a failure.
        bool stderr = file.Category == "빌드·테스트" && line.StartsWith("[ERR] ", StringComparison.Ordinal);
        if (stderr) line = line[6..].TrimStart();
        var compiler = Compiler.Match(line);
        string? fileLevel = global::Core.Util.CoreLogFileName.GetLevel(Path.GetFileName(file.Path), ignoreCase: true);
        string level, code;
        if (compiler.Success)
        {
            code = compiler.Groups["code"].Value.ToUpperInvariant();
            level = compiler.Value.StartsWith("warning", StringComparison.OrdinalIgnoreCase) || compiler.Value.StartsWith("경고", StringComparison.Ordinal) ? "경고" : "오류";
        }
        else if (fileLevel == "ERROR" || Path.GetFileName(file.Path).StartsWith("1_ERROR", StringComparison.OrdinalIgnoreCase)) { level = "오류"; code = "CORE_ERROR"; }
        else if (fileLevel == "WARNING" || Path.GetFileName(file.Path).StartsWith("1_WARNING", StringComparison.OrdinalIgnoreCase)) { level = "경고"; code = "CORE_WARNING"; }
        else if (ErrorMarker.IsMatch(line)) { level = "오류"; code = "LOG_ERROR"; }
        else if (WarnMarker.IsMatch(line)) { level = "경고"; code = "LOG_WARN"; }
        else if (ExitCode.Match(line) is { Success: true } exit &&
            int.TryParse(exit.Groups["code"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) && n != 0)
        { level = "오류"; code = "EXIT_" + n.ToString(CultureInfo.InvariantCulture); }
        else if (line.StartsWith("[END] canceled or failed", StringComparison.OrdinalIgnoreCase))
        { level = "확인"; code = "CANCELED_OR_FAILED"; }
        else if (stderr) { level = "확인"; code = "STDERR"; }
        else return null;
        return new(file.Category, level, code, Redact(line), file.Path, time, fileTime);
    }

    private static Incident? FromReport(FileSource file, JsonElement root, DateTimeOffset modified)
    {
        if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException("보고서 객체 형식 오류");
        string Read(string key) => root.TryGetProperty(key, out var value) && value.ValueKind != JsonValueKind.Null ? value.ToString() : "-";
        bool fileTime = !DateTimeOffset.TryParse(Read("observedUtc"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time);
        if (fileTime) time = modified;
        string server = Redact(Read("server"));
        if (file.Format == "crash")
        {
            if (!root.TryGetProperty("expected", out var expected) || expected.ValueKind != JsonValueKind.False)
                return new(file.Category, "확인", "CRASH_REPORT", "장애 보고서 유형 확인 필요: " + server, file.Path, time, fileTime);
            return new(file.Category, "오류", "UNEXPECTED_EXIT", $"서버 {server} 비정상 종료 / PID {Redact(Read("processId"))} / 종료 코드 {Redact(Read("exitCode"))} / 재시작 차단 {Redact(Read("restartBlocked"))}",
                file.Path, time, fileTime);
        }
        string classification = ServerManagerDialog.ClassifyShutdownHistory(root, out string detail);
        if (classification == "정상 종료") return null;
        return new(file.Category, classification == "진단 누락" ? "확인" : "오류", "SHUTDOWN", Redact(server + " | " + classification + " | " + detail), file.Path, time, fileTime);
    }
}
