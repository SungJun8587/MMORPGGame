#nullable enable
using System;
using System.IO;
using System.Text.Json;
using System.Collections.Concurrent;

namespace Game.Configuration;

// Immutable startup settings, resolved next to the executable (not the working directory).
internal static class FeatureJson
{
    private static readonly ConcurrentDictionary<string, JsonElement> Files = new();
    private static string ResolveFeaturePath(string file)
    {
        for (DirectoryInfo? dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            if (Directory.Exists(Path.Combine(dir.FullName, "GatewayServer")) &&
                Directory.Exists(Path.Combine(dir.FullName, "ZoneServer")))
                return Path.Combine(dir.FullName, "Config", Path.GetFileName(file));
        return Path.Combine(AppContext.BaseDirectory, "Config", Path.GetFileName(file));
    }
    private static JsonElement Load(string file)
    {
        string path = ResolveFeaturePath(file);
        string? configured = null;
#if CONFIG_TOPOLOGY
        configured = global::Game.ZoneCommon.TopologyRuntime.Read(file);
#endif
        if (configured == null && !File.Exists(path)) return default;
        using var doc = JsonDocument.Parse(configured ?? File.ReadAllText(path));
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException(file + ": expected JSON object");
        return doc.RootElement.Clone();
    }
    private static JsonElement Find(string file, string key)
    {
        var value = Files.GetOrAdd(file, Load);
        foreach (string part in key.Split('.'))
        {
            if (value.ValueKind == JsonValueKind.Undefined) return default;
            if (value.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException(file + ": invalid section for " + key);
            if (!value.TryGetProperty(part, out var next)) return default;
            value = next;
        }
        return value;
    }
    internal static bool Flag(string file, string key, bool fallback = false)
    {
        var v = Find(file, key);
        if (v.ValueKind == JsonValueKind.Undefined) return fallback;
        if (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False) return v.GetBoolean();
        throw new InvalidDataException(file + ": expected boolean for " + key);
    }
    internal static string? Text(string file, string key)
    {
        var v = Find(file, key);
        if (v.ValueKind == JsonValueKind.Undefined || v.ValueKind == JsonValueKind.Null) return null;
        if (v.ValueKind == JsonValueKind.String) return v.GetString();
        if (v.ValueKind == JsonValueKind.Number) return v.GetRawText();
        throw new InvalidDataException(file + ": expected string or number for " + key);
    }
}
