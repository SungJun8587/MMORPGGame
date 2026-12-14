using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Encodings.Web;

namespace Core.Util;

public static class GameDataManifest
{
    /// <param name="root">데이터 폴더.</param>
    /// <param name="scope">포함할 파일 범위.</param>
    /// <param name="requiredFile">목록에 반드시 있어야 하는 파일(root 기준 '/' 경로). null 이나 빈 문자열이면 검사하지 않는다.</param>
    public static string Verify(string root, string scope, string? requiredFile = "Hero.json")
    {
        if (scope != "server" && scope != "client") throw new InvalidDataException("Invalid scope");
        root = Path.GetFullPath(root);
        var files = new SortedDictionary<string, (long Size, string Hash)>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Scan(string dir)
        {
            if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("Reparse point");
            foreach (string p in Directory.EnumerateFileSystemEntries(dir))
            {
                var attr = File.GetAttributes(p);
                if ((attr & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("Reparse point");
                if ((attr & FileAttributes.Directory) != 0) { Scan(p); continue; }
                string rel = Path.GetRelativePath(root, p).Replace(Path.DirectorySeparatorChar, '/');
                if (rel == "Manifest.json") continue;
                if (scope == "server" && !rel.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) continue;
                if (scope == "client" && !rel.EndsWith(".json", StringComparison.Ordinal)) throw new InvalidDataException("Unexpected client file");
                // DS05 supports portable ASCII inventory paths; reject ambiguous names.
                if (rel.Any(c => c < 32 || c > 126 || c == ':' || c == '\\' || c == '"') || !seen.Add(rel)) throw new InvalidDataException("Invalid inventory path");
                using var stream = File.OpenRead(p);
                files.Add(rel, (stream.Length, Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant()));
            }
        }
        Scan(root);
        if (!string.IsNullOrEmpty(requiredFile) && !seen.Contains(requiredFile)) throw new InvalidDataException("Missing " + requiredFile);
        using var doc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(root, "Manifest.json")));
        var m = doc.RootElement;
        static void Keys(JsonElement e, params string[] keys)
        {
            var actual = e.EnumerateObject().Select(p => p.Name).OrderBy(x => x, StringComparer.Ordinal);
            if (!actual.SequenceEqual(keys.OrderBy(x => x, StringComparer.Ordinal))) throw new InvalidDataException("Invalid manifest keys");
        }
        Keys(m, "schemaVersion", "scope", "files", "dataVersion");
        if (m.GetProperty("schemaVersion").GetInt32() != 1 || m.GetProperty("scope").GetString() != scope) throw new InvalidDataException("Manifest scope/schema mismatch");
        var entries = m.GetProperty("files").EnumerateArray().ToArray();
        if (entries.Length != files.Count) throw new InvalidDataException("Inventory count mismatch");
        using var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            w.WriteStartObject(); w.WriteStartArray("files");
            int i = 0;
            foreach (var pair in files)
            {
                var e = entries[i++]; Keys(e, "path", "size", "sha256");
                if (e.GetProperty("path").GetString() != pair.Key || e.GetProperty("size").GetInt64() != pair.Value.Size || e.GetProperty("sha256").GetString() != pair.Value.Hash) throw new InvalidDataException("Inventory mismatch: " + pair.Key);
                w.WriteStartObject(); w.WriteString("path", pair.Key); w.WriteString("sha256", pair.Value.Hash); w.WriteNumber("size", pair.Value.Size); w.WriteEndObject();
            }
            w.WriteEndArray(); w.WriteNumber("schemaVersion", 1); w.WriteString("scope", scope); w.WriteEndObject();
        }
        string version = Convert.ToHexString(SHA256.HashData(buffer.ToArray())).ToLowerInvariant();
        if (m.GetProperty("dataVersion").GetString() != version) throw new InvalidDataException("DataVersion mismatch");
        return version;
    }
}
