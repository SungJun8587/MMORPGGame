using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Unicode;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Game.Tool;

/// <summary>Edits source settings without replacing unknown JSON properties.</summary>
internal static class ClientSettingsStore
{
    internal const string ViewerFile = "GameViewer.json";
    internal const string EngineFile = "EngineSettings.json";
    internal const string UserFile = "UserSettings.json";
    // Keep Unicode (including Hangul) readable while retaining JSON escaping
    // for quotation marks, backslashes, control characters and HTML-sensitive characters.
    internal static readonly JsonSerializerOptions Pretty = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All)
    };
    internal static string ResolveConfig(string repositoryRoot)
    {
        var loader = ProjectHealthSettingsLoader.Load(repositoryRoot);
        var target = loader.GetTarget("GameViewer");
        string project = loader.GetTargetDirectory(target);
        if (!Directory.Exists(project))
            throw new DirectoryNotFoundException("GameViewer 프로젝트 폴더 없음: " + project);
        return ProjectHealthSettingsLoader.ResolveRelative(project, "Config");
    }

    internal static string FilePath(string config, string name)
    {
        if (name != ViewerFile && name != EngineFile && name != UserFile) throw new InvalidDataException("지원하지 않는 설정 파일");
        return ProjectHealthSettingsLoader.ResolveRelative(config, name);
    }

    internal static JsonObject Defaults(string name) => Parse(name switch
    {
        ViewerFile => ViewerDefaults,
        EngineFile => EngineDefaults,
        UserFile => UserDefaults,
        _ => throw new InvalidDataException("지원하지 않는 설정 파일")
    });

    internal static JsonObject Parse(string text)
    {
        using var doc = JsonDocument.Parse(text);
        CheckDuplicates(doc.RootElement);
        return JsonNode.Parse(text) as JsonObject ?? throw new InvalidDataException("JSON 최상위 값은 객체여야 합니다.");
    }

    static void CheckDuplicates(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in element.EnumerateObject())
            {
                if (!names.Add(property.Name)) throw new InvalidDataException("중복 JSON 속성: " + property.Name);
                CheckDuplicates(property.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
            foreach (var item in element.EnumerateArray()) CheckDuplicates(item);
    }

    internal static JsonObject Parse(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes);
        using var reader = new StreamReader(stream, new UTF8Encoding(false, true), true);
        return Parse(reader.ReadToEnd());
    }

    internal static string PreviewOriginal(byte[] bytes)
    {
        // This is display-only normalization. A JSON file that already contains
        // Unicode escape sequences should be readable without rewriting the source.
        try { return Parse(bytes).ToJsonString(Pretty); }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or DecoderFallbackException)
        {
            // A malformed original can still be inspected when restoring a valid backup.
            using var stream = new MemoryStream(bytes);
            using var reader = new StreamReader(stream, Encoding.UTF8, true);
            return reader.ReadToEnd();
        }
    }

    internal static byte[]? Read(string path)
    {
        try { return File.ReadAllBytes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    internal static bool Same(byte[]? a, byte[]? b) =>
        a == null ? b == null : b != null && a.AsSpan().SequenceEqual(b);

    internal static string BackupFolder(string config, string name)
    {
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            Path.GetFullPath(config).ToUpperInvariant())));
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "GameTool", "ClientSettingsBackups", key, name);
    }

    internal static string? Save(string config, string name, JsonObject document, byte[]? expected)
    {
        Validate(name, document);
        string path = FilePath(config, name);
        if (!Same(Read(path), expected)) throw new IOException("디스크 파일이 변경되었습니다. 다시 읽은 후 수정하세요.");
        Directory.CreateDirectory(config);
        string? backup = null;
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, document.ToJsonString(Pretty) + Environment.NewLine, new UTF8Encoding(false));
            // Check again after staging; never replace an unexpectedly created file.
            if (!Same(Read(path), expected)) throw new IOException("저장 중 설정 파일이 변경되었습니다.");
            if (expected == null) File.Move(temp, path, false);
            else
            {
                string folder = BackupFolder(config, name);
                Directory.CreateDirectory(folder);
                backup = Path.Combine(folder, DateTime.Now.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture)
                    + "-" + Guid.NewGuid().ToString("N") + ".json");
                // Keep an exact previous-byte backup out of the publish Config directory.
                File.WriteAllBytes(backup, expected);
                if (!Same(Read(path), expected)) throw new IOException("백업 중 설정 파일이 변경되었습니다.");
                File.Replace(temp, path, null);
            }
            return backup;
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    // Missing keys in an existing document remain missing unless explicitly edited/reset.
    // Case-insensitive lookup preserves the spelling of existing keys.
    internal static string Key(JsonObject obj, string key) =>
        obj.Select(p => p.Key).FirstOrDefault(k => k.Equals(key, StringComparison.OrdinalIgnoreCase)) ?? key;
    internal static JsonNode? Get(JsonObject obj, string key) => obj[Key(obj, key)];
    internal static bool Has(JsonObject obj, string key) => obj.ContainsKey(Key(obj, key));
    internal static void Set(JsonObject obj, string key, JsonNode? value) => obj[Key(obj, key)] = value;
    internal static JsonObject Group(JsonObject obj, string key, bool create)
    {
        if (Get(obj, key) is JsonObject group) return group;
        if (Has(obj, key)) throw new InvalidDataException(key + " 값은 JSON 객체여야 합니다.");
        if (!create) return new JsonObject();
        var result = new JsonObject(); Set(obj, key, result); return result;
    }

    internal static void RestoreKnown(JsonObject current, JsonObject defaults)
    {
        foreach (var pair in defaults)
        {
            if (pair.Value is JsonObject group) RestoreKnown(Group(current, pair.Key, true), group);
            // Retain existing server records and their additional fields.
            else if (pair.Value is JsonArray && Has(current, pair.Key)) continue;
            else Set(current, pair.Key, pair.Value?.DeepClone());
        }
    }

    internal static void LowLoad(JsonObject document)
    {
        var g = Group(document, "Graphics", true);
        foreach (string key in new[] { "EnablePbr", "EnableGpuWater", "EnablePostProcessing",
            "EnableHqShadows", "EnableHqLight", "EnableHqTerrain" })
            Set(g, key, JsonValue.Create(false));
    }

    internal static string Display(JsonNode? node)
        => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : node?.ToJsonString() ?? "null";

    internal static JsonNode? ParseValue(string key, JsonNode? sample, string value)
    {
        if (sample is JsonValue v && v.TryGetValue<string>(out _)) return JsonValue.Create(value);
        if (sample is JsonValue b && b.TryGetValue<bool>(out _))
        {
            if (bool.TryParse(value, out bool flag)) return JsonValue.Create(flag);
            throw new InvalidDataException(key + ": true 또는 false가 필요합니다.");
        }
        if (sample == null && string.Equals(value.Trim(), "null", StringComparison.OrdinalIgnoreCase)) return null;
        if (sample is JsonValue n && n.TryGetValue<long>(out _))
        {
            if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long integer))
                return JsonValue.Create(integer);
            throw new InvalidDataException(key + ": 정수가 필요합니다.");
        }
        if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double number) && double.IsFinite(number))
            return JsonValue.Create(number);
        throw new InvalidDataException(key + ": 유효한 숫자가 필요합니다 (소수점은 . 사용).");
    }

    internal static void Validate(string name, JsonObject doc)
    {
        // Validate only present known properties; do not invent runtime defaults for missing values.
        ValidateShape(doc, Defaults(name), "");
        if (name == ViewerFile)
        {
            CheckText(doc, "Host"); CheckText(doc, "DataDir");
            CheckInteger(doc, "Port", 1, 65535);
            foreach (string key in new[] { "CharId", "ZoneId", "HeroId" }) CheckInteger(doc, key, 0, long.MaxValue);
            foreach (string key in new[] { "ConnectTimeoutMs", "MoveIntervalMs" }) CheckInteger(doc, key, 1, int.MaxValue);
            if (Has(doc, "Servers"))
            {
                if (Get(doc, "Servers") is not JsonArray servers) throw new InvalidDataException("Servers: 배열이 필요합니다.");
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var item in servers)
                {
                    if (item is not JsonObject server) throw new InvalidDataException("Servers: 서버 객체가 필요합니다.");
                    foreach (string key in new[] { "Name", "Host", "Port" })
                        if (!Has(server, key)) throw new InvalidDataException("Servers." + key + ": 필수 값입니다.");
                    CheckText(server, "Name"); CheckText(server, "Host"); CheckInteger(server, "Port", 1, 65535);
                    if (!names.Add(Get(server, "Name")!.GetValue<string>().Trim()))
                        throw new InvalidDataException("중복 서버 이름: " + Get(server, "Name"));
                }
            }
        }
        else if (name == UserFile)
        {
            // The runtime reads these names exactly. Do not report a valid but ignored seed.
            if (doc["Version"] == null || doc["View"] is not JsonObject view)
                throw new InvalidDataException("UserSettings: Version과 View 객체가 필요합니다.");
            CheckInteger(doc, "Version", 1, 1);
            var known = Group(Defaults(UserFile), "View", false);
            foreach (var item in known)
                if (Has(view, item.Key) && !view.ContainsKey(item.Key))
                    throw new InvalidDataException("View." + item.Key + ": JSON 키의 대소문자를 확인하세요.");
            CheckInteger(view, "Quality", 0, 2);
            foreach (string key in new[] { "UiScalePercent", "TopHudScalePercent", "CombatHudScalePercent", "DockScalePercent", "TrackerScalePercent" })
                CheckInteger(view, key, 100, 150);
            foreach (string key in new[] { "VolumePercent", "BgmVolumePercent" }) CheckInteger(view, key, 0, 100);
            CheckInteger(view, "FeedbackPercent", 0, 150);
            CheckInteger(view, "MiniMapZoom", 1, 4);
            CheckInteger(view, "PotionPolicy", 0, 2);
            foreach (string key in new[] { "AutoPotionHpPercent", "AutoPotionMpPercent" }) CheckInteger(view, key, 10, 90);
        }
        else
        {
            CheckInteger(doc, "Version", 1, 1);
            CheckInteger(Group(doc, "Graphics", false), "HqAnisotropy", 1, 16);
            var camera = Group(doc, "Camera", false);
            if (Get(camera, "Fov") is JsonValue fov && (Number(fov) <= 0 || Number(fov) >= 180))
                throw new InvalidDataException("Camera.Fov: 0보다 크고 180보다 작아야 합니다.");
            var post = Group(doc, "PostProcessing", false);
            foreach (string key in new[] { "MediumBloomStrength", "HighBloomStrength" })
                if (Get(post, key) is JsonValue bloom && Number(bloom) < 0)
                    throw new InvalidDataException(key + ": 음수는 허용되지 않습니다.");
        }
    }

    static double Number(JsonNode node)
    {
        if (!double.TryParse(node.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double n) || !double.IsFinite(n))
            throw new InvalidDataException("유효한 숫자가 필요합니다.");
        return n;
    }
    static void CheckText(JsonObject o, string key)
    {
        if (!Has(o, key)) return;
        if (Get(o, key) is not JsonValue v || !v.TryGetValue<string>(out var s) || string.IsNullOrWhiteSpace(s))
            throw new InvalidDataException(key + ": 빈 문자열은 허용되지 않습니다.");
    }
    static void CheckInteger(JsonObject o, string key, long min, long max)
    {
        if (!Has(o, key)) return;
        if (!long.TryParse(Get(o, key)?.ToJsonString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long n) || n < min || n > max)
            throw new InvalidDataException(key + ": 허용 범위 " + min + " ~ " + max);
    }
    static void ValidateShape(JsonObject doc, JsonObject template, string prefix)
    {
        foreach (var p in template)
        {
            if (!Has(doc, p.Key)) continue;
            var value = Get(doc, p.Key);
            string key = prefix + p.Key;
            if (p.Value is JsonObject sub)
            {
                if (value is not JsonObject group) throw new InvalidDataException(key + ": 객체가 필요합니다.");
                ValidateShape(group, sub, key + ".");
            }
            else if (p.Value is JsonArray)
            {
                if (value is not JsonArray) throw new InvalidDataException(key + ": 배열이 필요합니다.");
            }
            else if (p.Value == null)
            {
                if (value != null) _ = Number(value);
            }
            else if (p.Value is JsonValue v)
            {
                if (v.TryGetValue<string>(out _))
                {
                    if (value is not JsonValue actual || !actual.TryGetValue<string>(out _)) throw new InvalidDataException(key + ": 문자열이 필요합니다.");
                }
                else if (v.TryGetValue<bool>(out _))
                {
                    if (value is not JsonValue actual || !actual.TryGetValue<bool>(out _)) throw new InvalidDataException(key + ": 논리값이 필요합니다.");
                }
                else
                {
                    if (value == null) throw new InvalidDataException(key + ": 숫자가 필요합니다.");
                    _ = Number(value);
                    if (v.TryGetValue<long>(out _)) CheckInteger(doc, p.Key, long.MinValue, long.MaxValue);
                }
            }
        }
    }

    const string ViewerDefaults = """
    {
      "Host": "127.0.0.1",
      "Port": 7000,
      "CharId": 900001,
      "MultiInstance": true,
      "UseAccount": false,
      "ZoneId": 1,
      "HeroId": 1,
      "DataDir": "GameData",
      "Auto": true,
      "AdminTool": false,
      "SkipHeroSelect": false,
      "ConnectTimeoutMs": 3000,
      "MoveIntervalMs": 120,
      "Servers": [
        {
          "Name": "로컬 서버",
          "Host": "127.0.0.1",
          "Port": 7000
        }
      ]
    }
    """;
    const string EngineDefaults = """
    {
      "Version": 1,
      "Graphics": {
        "Enable3D": true,
        "Enable3DZone": true,
        "EnableGpuGroundRendering": true,
        "EnableGpuGroundChunkRecovery": true,
        "EnableGpuWorldObjectRuns": false,
        "EnableSceneFramebuffer": false,
        "EnableGpuWater": false,
        "EnablePostProcessing": false,
        "Enable3DMonster": true,
        "EnablePbr": false,
        "EnableGlUi": true,
        "EnableDirectAtlas": false,
        "EnableTextCache": true,
        "EnablePanda": true,
        "EnableForestBackdrop": true,
        "EnableHqTerrain": false,
        "EnableHqAsync": true,
        "EnableHqGpuCache": true,
        "EnableHqLod": true,
        "EnableHqOcclusion": false,
        "EnableHqDiskCache": false,
        "EnableHqLight": false,
        "EnableHqShadows": false,
        "HqAnisotropy": 8,
        "EnableAsyncMonsterReadback": true
      },
      "Camera": {
        "Pitch": null,
        "Fov": null
      },
      "PostProcessing": {
        "MediumBloomStrength": 0.12,
        "HighBloomStrength": 0.22
      },
      "Diagnostics": {
        "EnablePerformanceLog": true
      }
    }
    """;
    const string UserDefaults = """
    {
      "Version": 1,
      "View": {
        "Quality": 2,
        "UiScalePercent": 125,
        "TopHudScalePercent": 110,
        "CombatHudScalePercent": 110,
        "DockScalePercent": 115,
        "TrackerScalePercent": 100,
        "SfxOn": true,
        "VolumePercent": 100,
        "BgmOn": true,
        "BgmVolumePercent": 60,
        "ShowFps": true,
        "ShowDamageNumbers": true,
        "ShowScreenFx": true,
        "WeatherOn": true,
        "ReduceShake": false,
        "FeedbackPercent": 100,
        "MiniMapZoom": 2,
        "MapShowMonsters": true,
        "MapShowBosses": true,
        "MapShowNpcs": true,
        "MapShowRegions": true,
        "AutoPotionHp": true,
        "AutoPotionHpPercent": 50,
        "AutoPotionMp": true,
        "AutoPotionMpPercent": 30,
        "AutoPickup": true,
        "PotionPolicy": 0,
        "AutoLogin": true
      }
    }
    """;
}
