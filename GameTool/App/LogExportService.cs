using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Game.Tool;

internal static class LogExportService
{
    internal sealed record Row(DateTime Time, bool Estimated, string Source, string Level, string Message, string Path);
    private static readonly UTF8Encoding Utf8 = new(true);
    private static void Publish(string destination, Action<string> write)
    {
        destination = Path.GetFullPath(destination);
        LogStorageService.CheckNoLinks(Path.GetDirectoryName(destination)!);
        string temp = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try { write(temp); File.Move(temp, destination, false); }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
    internal static void Report(string destination, Row[] rows)
    {
        rows = rows.Select(r => r with { Message = Mask(r.Message), Path = System.IO.Path.GetFileName(r.Path), Source = Mask(r.Source) }).OrderBy(r => r.Time).ToArray();
        Publish(destination, temp => {
            switch (Path.GetExtension(destination).ToLowerInvariant())
            {
                case ".json": File.WriteAllText(temp, JsonSerializer.Serialize(new { Scope = "LG12 retained snapshot", Rows = rows }, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }), Utf8); break;
                case ".csv":
                    using (var w = new StreamWriter(temp, false, Utf8)) {
                        w.WriteLine("Time,Estimated,Source,Level,Message,Path");
                        foreach (var r in rows) w.WriteLine(string.Join(",", new[] { r.Time.ToString("O"), r.Estimated.ToString(), r.Source, r.Level, r.Message, r.Path }.Select(Csv)));
                    } break;
                case ".html":
                    using (var w = new StreamWriter(temp, false, Utf8)) {
                        w.WriteLine("<!doctype html><html lang=\"ko\"><meta charset=\"utf-8\"><title>장애 분석</title><style>body{font:15px sans-serif;margin:2em}table{border-collapse:collapse;width:100%}td,th{border:1px solid #ccc;padding:6px;overflow-wrap:anywhere}th{background:#eee}</style><h1>장애 분석 보고서</h1><p>최근 수집 로그 스냅샷 (전체 운영 통계 아님). Estimated=True: 수집 시각.</p>");
                        w.WriteLine("<h2>서버별 통계</h2><ul>");
                        foreach (var g in rows.GroupBy(r => r.Source)) w.WriteLine($"<li>{H(g.Key)}: 전체 {g.Count()}, 오류 {g.Count(r=>r.Level=="ERROR")}, 경고 {g.Count(r=>r.Level=="WARNING")}</li>");
                        w.WriteLine("</ul><h2>타임라인</h2><table><tr><th>시간</th><th>추정</th><th>서버</th><th>레벨</th><th>메시지</th><th>파일</th></tr>");
                        foreach (var r in rows) w.WriteLine("<tr>" + string.Concat(new[] { r.Time.ToString("O"), r.Estimated.ToString(), r.Source, r.Level, r.Message, r.Path }.Select(v=>"<td>"+H(v)+"</td>")) + "</tr>");
                        w.WriteLine("</table></html>");
                    } break;
                default: throw new InvalidOperationException("CSV, JSON, HTML 형식만 지원합니다.");
            }
        });
    }
    // Best-effort masking; unstructured secrets may still be present.
    internal static string Mask(string value)
    {
        value = System.Text.RegularExpressions.Regex.Replace(value,
            @"(?i)\b(Bearer|Basic)\s+[A-Za-z0-9+/_.=~-]+", "$1 [REDACTED]", System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        return System.Text.RegularExpressions.Regex.Replace(value,
            "(?i)([\"']?(?:password|passwd|pwd|secret|token|access[_-]?token|refresh[_-]?token|api[_-]?key|authorization|connectionstring)[\"']?\\s*[:=]\\s*)(?:\"[^\"]*\"|'[^']*'|[^\\s,;]+)",
            "$1[REDACTED]", System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    }
    private static string H(string value) => WebUtility.HtmlEncode(value);
    private static string Csv(string value)
    {
        string trimmed = value.TrimStart();
        if (trimmed.Length > 0 && "=+-@".Contains(trimmed[0]) || value.StartsWith('\t') || value.StartsWith('\r') || value.StartsWith('\n')) value = "'" + value;
        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }
    internal static void Archive(string root, string destination, string[] paths)
    {
        root = Path.GetFullPath(root);
        LogStorageService.CheckNoLinks(root);
        Publish(destination, temp => {
            var hashes = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
            using (var zip = ZipFile.Open(temp, ZipArchiveMode.Create)) {
                foreach (string path in paths.Distinct(StringComparer.OrdinalIgnoreCase)) {
                    string full = Path.GetFullPath(path), rel = Path.GetRelativePath(root, full);
                    if (Path.IsPathRooted(rel) || rel == ".." || rel.StartsWith(".." + Path.DirectorySeparatorChar) || !full.EndsWith(".log", StringComparison.OrdinalIgnoreCase)) throw new IOException("관리 범위 밖의 파일입니다.");
                    LogStorageService.CheckNoLinks(Path.GetDirectoryName(full)!);
                    if ((File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0) throw new IOException("연결 파일은 보관할 수 없습니다.");
                    using var input = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read);
                    string name = "logs/" + rel.Replace('\\','/');
                    using var output = zip.CreateEntry(name, CompressionLevel.Optimal).Open();
                    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    byte[] buffer = new byte[65536]; int n;
                    while ((n = input.Read(buffer, 0, buffer.Length)) != 0) { output.Write(buffer, 0, n); hash.AppendData(buffer, 0, n); }
                    hashes.Add(name, Convert.ToHexString(hash.GetHashAndReset()));
                }
                using var manifest = zip.CreateEntry("manifest.json").Open();
                JsonSerializer.Serialize(manifest, hashes);
            }
            using var verify = ZipFile.OpenRead(temp);
            foreach (var pair in hashes) {
                using var stream = (verify.GetEntry(pair.Key) ?? throw new IOException("ZIP 항목 누락")).Open();
                if (Convert.ToHexString(SHA256.HashData(stream)) != pair.Value) throw new IOException("ZIP 해시 불일치");
            }
        });
    }
}
