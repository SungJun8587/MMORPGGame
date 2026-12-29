using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using GameViewer.Core.Logic;

namespace GameViewer.Core.Config
{
    /// <summary>Player-owned data, isolated from the installed/deployed engine profile.
    /// One file per installation and Windows user; no writes from read/migration paths.</summary>
    internal static class UserSettingsStore
    {
        private static readonly JsonSerializerOptions Options = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };
        private static readonly object Gate = new();
        private static string lastError;
        internal static string SettingsPath
        {
            get
            {
                string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (string.IsNullOrWhiteSpace(local)) throw new IOException("LocalApplicationData is unavailable.");
                string install = Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppContext.BaseDirectory));
                if (OperatingSystem.IsWindows()) install = install.ToUpperInvariant();
                string id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(install)));
                return Path.Combine(local, "MMORPGGame", "GameViewer", id, "UserSettings.json");
            }
        }

        private static JsonObject Read(string path)
        {
            string text;
            try { text = File.ReadAllText(path); }
            catch (FileNotFoundException) { return new JsonObject { ["Version"] = 1 }; }
            catch (DirectoryNotFoundException) { return new JsonObject { ["Version"] = 1 }; }
            var root = JsonNode.Parse(text) as JsonObject ?? throw new InvalidDataException("UserSettings must be a JSON object.");
            if (root["Version"]?.GetValue<int>() != 1) throw new InvalidDataException("Unsupported UserSettings version.");
            foreach (string key in new[] { "View", "HudLayout", "WindowLayout" })
                if (root.ContainsKey(key) && root[key] is not JsonObject)
                    throw new InvalidDataException("Invalid UserSettings section: " + key);
            return root;
        }

        private static void Report(string error)
        {
            lock (Gate)
            {
                if (lastError == error) return;
                lastError = error;
                Console.Error.WriteLine("UserSettings: " + error);
            }
        }

        internal static JsonObject LoadSnapshot()
        {
            try { return Read(SettingsPath); }
            catch (Exception ex) { Report(ex.Message); return null; }
        }

        internal static ViewSettings LoadView(string legacyPath)
        {
            var root = LoadSnapshot();
            if (root?["View"] is JsonObject view)
            {
                var settings = new ViewSettings();
                if (settings.FromJson(view.ToJsonString())) return settings;
                Report("Invalid View data; reading legacy settings without modifying it.");
            }
            // Migration takes priority over shipped defaults. Do not create or rewrite
            // the legacy file or seed during loading, even when a file is invalid.
            try
            {
                if (File.Exists(legacyPath))
                {
                    var legacy = new ViewSettings();
                    if (legacy.FromJson(File.ReadAllText(legacyPath))) return legacy;
                    Report("Invalid legacy settings; using shipped user defaults.");
                }
            }
            catch (Exception ex) { Report(ex.Message); }

            try
            {
                string seedPath = Path.Combine(AppContext.BaseDirectory, "Config", "UserSettings.json");
                var seed = Read(seedPath);
                if (seed["View"] is JsonObject defaults)
                {
                    var settings = new ViewSettings();
                    if (settings.FromJson(defaults.ToJsonString())) return settings;
                    Report("Invalid shipped user defaults; using built-in defaults.");
                }
            }
            catch (Exception ex) { Report(ex.Message); }
            return new ViewSettings();
        }

        internal static bool SaveView(ViewSettings view)
        {
            try
            {
                var values = JsonNode.Parse(view.ToJson()) as JsonObject ?? throw new InvalidDataException("Invalid View settings.");
                return Update(root =>
                {
                    var section = root["View"] as JsonObject ?? new JsonObject();
                    foreach (var pair in values) section[pair.Key] = pair.Value?.DeepClone();
                    if (section.Parent == null) root["View"] = section;
                }, out _);
            }
            catch (Exception ex) { Report(ex.Message); return false; }
        }

        internal static bool SaveLayout(EngineSettings settings, out string error)
        {
            return Update(root =>
            {
                var hud = root["HudLayout"] as JsonObject ?? new JsonObject();
                hud["MenuX"] = Math.Clamp(settings.HudLayout?.MenuX ?? 100, 0, 100);
                hud["MenuY"] = Math.Clamp(settings.HudLayout?.MenuY ?? 0, 0, 100);
                if (hud.Parent == null) root["HudLayout"] = hud;

                var layout = root["WindowLayout"] as JsonObject ?? new JsonObject();
                var windows = new JsonObject();
                foreach (var pair in settings.WindowLayout?.Windows ?? new System.Collections.Generic.Dictionary<string, WindowLayoutEntry>())
                {
                    if (pair.Value == null) continue;
                    var entry = new JsonObject { ["Pinned"] = pair.Value.Pinned };
                    if (pair.Value.X.HasValue && pair.Value.Y.HasValue &&
                        float.IsFinite(pair.Value.X.Value) && float.IsFinite(pair.Value.Y.Value))
                    {
                        entry["X"] = pair.Value.X.Value; entry["Y"] = pair.Value.Y.Value;
                    }
                    windows[pair.Key] = entry;
                }
                // Player settings never save authored ordering, locked status or engine switches.
                layout["Windows"] = windows;
                if (layout.Parent == null) root["WindowLayout"] = layout;
            }, out error);
        }

        private static bool Update(Action<JsonObject> edit, out string error)
        {
            lock (Gate)
            {
                string temp = null;
                try
                {
                    string path = SettingsPath;
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    // Serialize read/modify/write operations across multiple viewer processes.
                    // Do not delete the lock file: its stable identity is the shared gate.
                    using var lease = OpenLease(path + ".lock");
                    var root = Read(path); // never overwrite a corrupt or unsupported user profile
                    edit(root);
                    temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    File.WriteAllText(temp, root.ToJsonString(Options) + Environment.NewLine, new UTF8Encoding(false));
                    if (File.Exists(path)) File.Replace(temp, path, null);
                    else File.Move(temp, path, false);
                    error = null; lastError = null; return true;
                }
                catch (Exception ex) { error = ex.Message; Report(error); return false; }
                finally { try { if (temp != null && File.Exists(temp)) File.Delete(temp); } catch { } }
            }
        }

        private static FileStream OpenLease(string path)
        {
            for (int attempt = 0; ; attempt++)
            {
                try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
                catch (IOException) when (attempt < 9) { Thread.Sleep(20); }
            }
        }
    }
}
