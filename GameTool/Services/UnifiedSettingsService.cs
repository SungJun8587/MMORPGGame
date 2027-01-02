using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Game.Tool;

/// <summary>Source-config only. No runtime config, credential export or automatic restore.</summary>
internal static class UnifiedSettingsService
{
    internal sealed record Entry(string Group, string Relative, string Kind, bool Editable)
    {
        public override string ToString() => Group + " / " + Relative;
    }
    internal const int MaxBytes = 2 * 1024 * 1024;

    internal static Entry[] Entries(string root)
    {
        var entries = new List<Entry>
        {
            new("공통 빌드", "GameTool/Config/ProjectHealthSettings.json", "health", true),
            new("Redis", "GameTool/Config/RedisHeartbeatMonitor.json", "redis", true),
            new("원격 서버", "GameTool/Config/ServerFleet.json", "syntax", false)
        };
        try
        {
            string config = ClientSettingsStore.ResolveConfig(root);
            foreach (string name in new[] { ClientSettingsStore.ViewerFile, ClientSettingsStore.EngineFile, ClientSettingsStore.UserFile })
                entries.Add(new("클라이언트", Path.GetRelativePath(root, Path.Combine(config, name)), name, true));
        }
        catch { /* client config is not guessed when build mapping is invalid */ }
        try
        {
            string server = ProjectHealthSettingsLoader.ResolveRelative(root, "GameServer/Config");
            if (Directory.Exists(server))
                foreach (var file in Directory.EnumerateFiles(server, "*.json").Take(200).OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
                    entries.Add(new("서버", Path.GetRelativePath(root, file), "syntax", false));
        }
        catch { /* independent groups remain available */ }
        foreach (string profile in new[] { "Local", "Docker", "Production" })
        {
            string relative = "GameServer/Config/Environments/" + profile + ".json";
            if (File.Exists(Path.Combine(root, relative)))
                entries.Add(new("서버 환경", relative, "environment-" + profile, true));
        }
        return entries.ToArray();
    }

    internal static string PathFor(string root, Entry entry) => ProjectHealthSettingsLoader.ResolveRelative(root, entry.Relative);
    internal static byte[] Read(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > MaxBytes) throw new IOException("설정 파일 크기 제한(2 MiB)을 초과했습니다.");
        using var memory = new MemoryStream();
        var buffer = new byte[8192]; int n;
        while ((n = stream.Read(buffer, 0, buffer.Length)) != 0)
        {
            if (memory.Length + n > MaxBytes) throw new IOException("설정 파일 크기 제한을 초과했습니다.");
            memory.Write(buffer, 0, n);
        }
        return memory.ToArray();
    }
    internal static string Decode(byte[] bytes)
    {
        // Strict UTF-8, with optional BOM.
        int start = bytes.AsSpan().StartsWith(new byte[] { 239, 187, 191 }) ? 3 : 0;
        return new UTF8Encoding(false, true).GetString(bytes, start, bytes.Length - start);
    }
    // WinForms multiline TextBox requires Windows line endings to display JSON reliably.
    // This is a display-only conversion; original/staged byte arrays remain authoritative.
    internal static string EditorLineEndings(string text) =>
        text.Replace("\r\n", "\n").Replace("\r", "\n").Replace("\n", "\r\n");

    internal static bool TryPrettyJson(string text, out string display)
    {
        try
        {
            // Use the same strict parser and Unicode-friendly options as the client settings editor.
            // Reject duplicate properties or malformed JSON rather than silently dropping data.
            var obj = ClientSettingsStore.Parse(text);
            string formatted = EditorLineEndings(obj.ToJsonString(ClientSettingsStore.Pretty));
            if (Encoding.UTF8.GetByteCount(formatted) <= MaxBytes)
            {
                display = formatted;
                return true;
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        {
            // Preserve invalid JSON for manual correction; never overwrite it from a preview.
        }
        display = EditorLineEndings(text);
        return false;
    }

    internal static string Preview(byte[] bytes, out bool formatted)
    {
        formatted = TryPrettyJson(Decode(bytes), out string display);
        return display;
    }

    internal static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    internal static void Validate(string root, Entry entry, byte[] bytes)
    {
        if (bytes.Length > MaxBytes) throw new IOException("설정 크기 제한(2 MiB) 초과");
        string text = Decode(bytes);
        var obj = ClientSettingsStore.Parse(text);
        if (entry.Kind == "health")
        {
            var loader = ProjectHealthSettingsLoader.Parse(root, PathFor(root, entry), text);
            loader.ValidateBuildSettings(); ProjectBuildPlanner.ValidateHierarchy(loader);
            foreach (var target in loader.Settings.BuildTargets)
            {
                string directory = loader.GetTargetDirectory(target);
                if (target.ExplicitTargets == null) throw new InvalidDataException("ExplicitTargets 배열이 필요합니다.");
                foreach (string p in target.ExplicitTargets) ProjectHealthSettingsLoader.ResolveRelative(directory, p);
                if (!string.IsNullOrWhiteSpace(target.PreferredTarget)) ProjectHealthSettingsLoader.ResolveRelative(directory, target.PreferredTarget);
                if (target.Enabled && !string.IsNullOrWhiteSpace(target.PublishProject)) loader.ResolvePublishProject(target);
                if (!string.IsNullOrWhiteSpace(target.ParentId)) loader.GetTarget(target.ParentId);
            }
            foreach (var check in loader.Settings.Groups.SelectMany(g => g.Checks))
            {
                if (check == null) throw new InvalidDataException("빈 상태 점검 항목");
                if (check.Root == "GameData" && string.IsNullOrWhiteSpace(check.BuildTargetId))
                    ProjectHealthSettingsLoader.ResolveRelative(root, check.Path); // lexical containment only; actual GameData root is checked at runtime
                else loader.ResolveCheckPath(check, null);
            }
        }
        else if (entry.Kind == "redis") ServerHeartbeatProbe.ParseOptions(text);
        else if (entry.Kind.StartsWith("environment-", StringComparison.Ordinal))
        {
            using var doc = JsonDocument.Parse(text);
            var profile = doc.RootElement;
            if (profile.EnumerateObject().Count() != 4 || profile.GetProperty("SchemaVersion").GetInt32() != 1 ||
                profile.GetProperty("RecoveryRoot").GetString() != "Runtime/ScopedRecovery")
                throw new InvalidDataException("환경 설정 스키마 또는 복구 경로 오류");
            foreach (string key in new[] { "MySqlEndpoint", "RedisEndpoint" })
            {
                var endpoint = profile.GetProperty(key);
                if (entry.Kind == "environment-Production" && endpoint.ValueKind == JsonValueKind.Null) continue;
                if (endpoint.ValueKind != JsonValueKind.Object || endpoint.EnumerateObject().Count() != 2 ||
                    string.IsNullOrWhiteSpace(endpoint.GetProperty("Host").GetString()) ||
                    endpoint.GetProperty("Port").GetInt32() is < 1 or > 65535)
                    throw new InvalidDataException("환경 접속 주소 오류: " + key);
            }
        }
        else if (entry.Kind != "syntax") ClientSettingsStore.Validate(entry.Kind, obj);
    }

    internal static string BackupFolder(string root, Entry entry)
    {
        string path = PathFor(root, entry);
        if (entry.Kind != "health" && entry.Kind != "redis" && entry.Kind != "syntax" && !entry.Kind.StartsWith("environment-", StringComparison.Ordinal))
            return ClientSettingsStore.BackupFolder(Path.GetDirectoryName(path)!, Path.GetFileName(path));
        return Path.Combine(DevelopmentWorkspaceService.StateDirectory(root, "UnifiedSettingsBackups"), entry.Kind);
    }

    internal static string Save(string root, Entry entry, byte[] expected, byte[] candidate)
    {
        if (!entry.Editable) throw new InvalidOperationException("조회 전용 설정입니다.");
        if (candidate.Length > MaxBytes) throw new IOException("설정 크기 제한 초과");
        Validate(root, entry, candidate);
        string path = PathFor(root, entry);
        if (!ClientSettingsStore.Same(Read(path), expected)) throw new IOException("외부 변경 감지: 다시 읽으세요.");
        if (ClientSettingsStore.Same(expected, candidate)) throw new InvalidOperationException("변경 사항 없음");
        string folder = BackupFolder(root, entry);
        Directory.CreateDirectory(folder);
        string backup = Path.Combine(folder, DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff") + "-" + Guid.NewGuid().ToString("N") + ".json");
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temp, candidate);
            File.WriteAllBytes(backup, expected);
            if (!ClientSettingsStore.Same(Read(PathFor(root, entry)), expected)) throw new IOException("백업 중 외부 변경 감지: 저장 중단");
            File.Replace(temp, path, null);
            return backup;
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    // Preview only changed property paths, never values (including secrets).
    internal static string[] Changes(byte[] previous, byte[] candidate)
    {
        var a = ClientSettingsStore.Parse(Decode(previous)); var b = ClientSettingsStore.Parse(Decode(candidate));
        var result = new List<string>();
        void Visit(System.Text.Json.Nodes.JsonNode? x, System.Text.Json.Nodes.JsonNode? y, string path)
        {
            if (result.Count >= 200 || System.Text.Json.Nodes.JsonNode.DeepEquals(x, y)) return;
            if (x is System.Text.Json.Nodes.JsonObject xo && y is System.Text.Json.Nodes.JsonObject yo)
            {
                foreach (var key in xo.Select(p => p.Key).Union(yo.Select(p => p.Key), StringComparer.Ordinal))
                {
                    string next = path + "/" + key.Replace("~", "~0").Replace("/", "~1");
                    if (!xo.ContainsKey(key)) result.Add("+ " + next);
                    else if (!yo.ContainsKey(key)) result.Add("- " + next);
                    else Visit(xo[key], yo[key], next);
                    if (result.Count >= 200) break;
                }
            }
            else result.Add("~ " + path);
        }
        Visit(a, b, "");
        return result.ToArray();
    }
}
