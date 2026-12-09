using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
namespace GameViewer.Core.Config
{
    internal static class UiLayoutDefaults
    {
        // Deployment directory, independent of the current working directory.
        private static string FilePath(string name) => Path.Combine(AppContext.BaseDirectory, "GameData", "UI", name + ".json");
        private static JsonObject Read(string name, JsonSerializerOptions options)
        {
            string path = FilePath(name);
            if (!File.Exists(path)) return null;
            try
            {
                var root = JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
                if (root?["Version"]?.GetValue<int>() != 1 || root[name] is not JsonObject section)
                    throw new InvalidDataException("Invalid layout version or section");
                return section;
            }
            catch (Exception ex) { Console.Error.WriteLine(name + ": " + ex.Message); return null; }
        }
        internal static void Apply(EngineSettings s, JsonSerializerOptions options)
        {
            s.HudLayout ??= new HudLayoutSettings();
            s.WindowLayout ??= new WindowLayoutSettings();
            s.WindowLayout.Windows ??= new();
            var hud = Read("HudLayout", options);
            if (hud != null) try
            {
                var h = hud.Deserialize<HudLayoutSettings>(options) ?? new HudLayoutSettings();
                // Only explicitly stored player menu positions override authored defaults.
                var personal = File.Exists(EngineConfig.ConfigPath) ? JsonNode.Parse(File.ReadAllText(EngineConfig.ConfigPath), documentOptions: new JsonDocumentOptions { AllowTrailingCommas=true, CommentHandling=JsonCommentHandling.Skip })?["HudLayout"] as JsonObject : null;
                if (personal?["MenuX"] != null) h.MenuX = s.HudLayout.MenuX;
                if (personal?["MenuY"] != null) h.MenuY = s.HudLayout.MenuY;
                foreach (var p in typeof(HudLayoutSettings).GetProperties())
                    if (p.PropertyType == typeof(int) && (p.Name.EndsWith("Scale") || p.Name.EndsWith("X") || p.Name.EndsWith("Y")))
                        p.SetValue(h, Math.Clamp((int)p.GetValue(h), p.Name.EndsWith("Scale") ? 60 : 0, p.Name.EndsWith("Scale") ? 140 : 100));
                s.HudLayout = h;
            } catch (Exception ex) { Console.Error.WriteLine("HudLayout: " + ex.Message); }
            var windows = Read("WindowLayout", options);
            if (windows != null) try
            {
                var authored = windows.Deserialize<WindowLayoutSettings>(options) ?? new WindowLayoutSettings();
                authored.Windows ??= new();
                foreach (var pair in s.WindowLayout.Windows)
                {
                    if (pair.Value == null) continue;
                    if (!authored.Windows.TryGetValue(pair.Key, out var e) || e == null) authored.Windows[pair.Key] = e = new WindowLayoutEntry();
                    e.Pinned = pair.Value.Pinned;
                    if (pair.Value.X.HasValue && pair.Value.Y.HasValue && float.IsFinite(pair.Value.X.Value) && float.IsFinite(pair.Value.Y.Value)) { e.X=pair.Value.X; e.Y=pair.Value.Y; }
                }
                s.WindowLayout = authored;
            } catch (Exception ex) { Console.Error.WriteLine("WindowLayout: " + ex.Message); }
        }
        internal static string SerializePersonal(EngineSettings s, JsonSerializerOptions options)
        {
            var root = JsonSerializer.SerializeToNode(s, options).AsObject();
            if (Read("HudLayout", options) != null) root["HudLayout"] = new JsonObject { ["MenuX"]=s.HudLayout.MenuX, ["MenuY"]=s.HudLayout.MenuY };
            if (Read("WindowLayout", options) != null && root["WindowLayout"]?["Windows"] is JsonObject entries)
                foreach (var pair in entries) if (pair.Value is JsonObject e) { e.Remove("Order"); e.Remove("Locked"); }
            return root.ToJsonString(options);
        }
    }
}
