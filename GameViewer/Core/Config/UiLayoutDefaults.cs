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
        internal static void Apply(EngineSettings s, JsonSerializerOptions options, JsonObject profile, JsonObject userProfile)
        {
            s.HudLayout ??= new HudLayoutSettings();
            s.WindowLayout ??= new WindowLayoutSettings();
            s.WindowLayout.Windows ??= new();
            var hud = Read("HudLayout", options);
            if (hud != null) try
            {
                var h = hud.Deserialize<HudLayoutSettings>(options) ?? new HudLayoutSettings();
                // Only explicitly stored player menu positions override authored defaults.
                var personal = Find(profile, "HudLayout") as JsonObject;
                if (Find(personal, "MenuX") != null) h.MenuX = s.HudLayout.MenuX;
                if (Find(personal, "MenuY") != null) h.MenuY = s.HudLayout.MenuY;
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
                // A saved user layout supersedes the legacy personal positions. If there is
                // no user layout yet, retain the previous EngineSettings migration semantics.
                if (userProfile?["WindowLayout"]?["Windows"] is not JsonObject)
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
        private static JsonNode Find(JsonObject obj, string name)
        {
            if (obj == null) return null;
            foreach (var property in obj)
                if (string.Equals(property.Key, name, StringComparison.OrdinalIgnoreCase)) return property.Value;
            return null;
        }

        // Apply only user-owned coordinates and pin choices on top of authored defaults.
        // Legacy layout is already applied above; absent user entries leave it intact.
        internal static void ApplyPersonal(EngineSettings s, JsonObject profile)
        {
            if (profile == null) return;
            if (profile["HudLayout"] is JsonObject hud)
            {
                if (hud["MenuX"] is JsonValue x && x.TryGetValue<int>(out int mx)) s.HudLayout.MenuX = Math.Clamp(mx, 0, 100);
                if (hud["MenuY"] is JsonValue y && y.TryGetValue<int>(out int my)) s.HudLayout.MenuY = Math.Clamp(my, 0, 100);
            }
            if (profile["WindowLayout"]?["Windows"] is JsonObject windows)
                foreach (var pair in windows)
                {
                    if (pair.Value is not JsonObject value || string.IsNullOrWhiteSpace(pair.Key)) continue;
                    if (!s.WindowLayout.Windows.TryGetValue(pair.Key, out var entry) || entry == null)
                        s.WindowLayout.Windows[pair.Key] = entry = new WindowLayoutEntry();
                    if (value["Pinned"] is JsonValue pin && pin.TryGetValue<bool>(out bool pinned)) entry.Pinned = pinned;
                    if (value["X"] is JsonValue px && px.TryGetValue<float>(out float vx) && float.IsFinite(vx) &&
                        value["Y"] is JsonValue py && py.TryGetValue<float>(out float vy) && float.IsFinite(vy))
                    { entry.X = vx; entry.Y = vy; }
                }
        }
    }
}
