using System;
using System.IO;
using System.Collections.Generic;
using System.Text.Json;
namespace GameViewer.Core.Config
{
    public static class EngineConfig
    {
        public static readonly string ConfigPath = Path.Combine(AppContext.BaseDirectory, "Config", "EngineSettings.json");
        private static readonly JsonSerializerOptions Options = new JsonSerializerOptions { WriteIndented = true, PropertyNameCaseInsensitive = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
        private static bool ValidProfile;
        private static readonly HashSet<string> ExplicitStartupFields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Runtime snapshot: UI edits Pending only; restart applies all engine switches consistently.
        public static EngineSettings Current { get; } = Load();
        public static EngineSettings Pending { get; } = JsonSerializer.Deserialize<EngineSettings>(JsonSerializer.Serialize(Current, Options), Options);
        public static string LoadError { get; private set; }
        // Ensure the snapshot is loaded on first use (not before startup fixture/profile selection).
        static EngineConfig() { }
        private static EngineSettings Load()
        {
            try
            {
                EngineSettings s = new EngineSettings();
                if (File.Exists(ConfigPath))
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(ConfigPath), new JsonDocumentOptions
                    {
                        AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip
                    });
                    s = doc.RootElement.Deserialize<EngineSettings>(Options);
                    foreach (var section in doc.RootElement.EnumerateObject())
                        if (section.Value.ValueKind == JsonValueKind.Object)
                            foreach (var property in section.Value.EnumerateObject())
                                ExplicitStartupFields.Add(section.Name + "." + property.Name);
                }
                if (s == null || s.Version != 1) throw new InvalidDataException("Unsupported engine settings version");
                s.Graphics ??= new GraphicsSettings(); s.Camera ??= new CameraSettings(); s.Display ??= new DisplaySettings();
                NormalizeStartup(s);
                s.Graphics.HqAnisotropy = Math.Clamp(s.Graphics.HqAnisotropy, 1, 16);
                s.PostProcessing ??= new PostProcessingSettings(); s.Diagnostics ??= new DiagnosticsSettings();
                if (!(s.Camera.Pitch >= 25f && s.Camera.Pitch <= 85f)) s.Camera.Pitch = null;
                if (!(s.Camera.Fov >= 15f && s.Camera.Fov <= 70f)) s.Camera.Fov = null;
                s.PostProcessing.MediumBloomStrength = Math.Clamp(s.PostProcessing.MediumBloomStrength, 0f, .5f);
                s.PostProcessing.HighBloomStrength = Math.Clamp(s.PostProcessing.HighBloomStrength, 0f, .5f);
                UiLayoutDefaults.Apply(s, Options);
                ValidProfile = File.Exists(ConfigPath);
                return s;
            }
            catch (Exception ex) { ValidProfile = false; ExplicitStartupFields.Clear(); LoadError = ex.Message; Console.Error.WriteLine("Engine config: " + ex.Message); return new EngineSettings(); }
        }
        // Keep the same ranges as the viewer's command-line validation.
        private static string NormalizeRenderer(string value) =>
            string.Equals(value, "skia", StringComparison.OrdinalIgnoreCase) ? "skia" : GraphicsSettings.DefaultRenderer;
        private static bool ValidScale(double value) => double.IsFinite(value) && value >= 2 && value <= 80;
        private static bool ValidEntityScale(double value) => double.IsFinite(value) && value >= .5 && value <= 3;
        private static bool ValidWidth(int value) => value >= 320 && value <= 8192;
        private static bool ValidHeight(int value) => value >= 240 && value <= 8192;

        private static void NormalizeStartup(EngineSettings s)
        {
            s.Graphics.Renderer = NormalizeRenderer(s.Graphics.Renderer);
            if (!ValidEntityScale(s.Graphics.EntityScale)) s.Graphics.EntityScale = GraphicsSettings.DefaultEntityScale;
            if (!ValidScale(s.Camera.PixelsPerUnit)) s.Camera.PixelsPerUnit = CameraSettings.DefaultPixelsPerUnit;
            if (!ValidWidth(s.Display.WindowWidth)) s.Display.WindowWidth = DisplaySettings.DefaultWindowWidth;
            if (!ValidHeight(s.Display.WindowHeight)) s.Display.WindowHeight = DisplaySettings.DefaultWindowHeight;
        }

        // Compatibility for a pre-migration profile. Only absent engine keys can be supplied
        // by the old profile. Resolve before CLI overrides; nothing is written automatically.
        internal static string AdoptLegacyStartup(string renderer, double? pixelsPerUnit, double? entityScale, int? width, int? height)
        {
            bool useRenderer = renderer != null && !ExplicitStartupFields.Contains("Graphics.Renderer");
            bool useScale = pixelsPerUnit.HasValue && !ExplicitStartupFields.Contains("Camera.PixelsPerUnit");
            bool useEntity = entityScale.HasValue && !ExplicitStartupFields.Contains("Graphics.EntityScale");
            bool useWidth = width.HasValue && !ExplicitStartupFields.Contains("Display.WindowWidth");
            bool useHeight = height.HasValue && !ExplicitStartupFields.Contains("Display.WindowHeight");
            if (useScale && !ValidScale(pixelsPerUnit.Value)) return "legacy PixelsPerUnit must be 2..80";
            if (useEntity && !ValidEntityScale(entityScale.Value)) return "legacy EntityScale must be 0.5..3";
            if (useWidth && !ValidWidth(width.Value)) return "legacy WindowWidth must be 320..8192";
            if (useHeight && !ValidHeight(height.Value)) return "legacy WindowHeight must be 240..8192";
            // Both snapshots receive the legacy values before the first window opens,
            // so an ordinary later UI save cannot accidentally discard these values.
            if (useRenderer) Current.Graphics.Renderer = Pending.Graphics.Renderer = NormalizeRenderer(renderer);
            if (useScale) Current.Camera.PixelsPerUnit = Pending.Camera.PixelsPerUnit = pixelsPerUnit.Value;
            if (useEntity) Current.Graphics.EntityScale = Pending.Graphics.EntityScale = entityScale.Value;
            if (useWidth) Current.Display.WindowWidth = Pending.Display.WindowWidth = width.Value;
            if (useHeight) Current.Display.WindowHeight = Pending.Display.WindowHeight = height.Value;
            return null;
        }

        // Only these experimental features participate. Never auto-enable
        // a quality option or an explicitly disabled feature.
        private static readonly string[] AutoGpuKeys =
        {
            nameof(GraphicsSettings.EnableGpuWorldObjectRuns),
            nameof(GraphicsSettings.EnableGpuDirectActorComposition),
            nameof(GraphicsSettings.EnableSharedRenderContexts),
            nameof(GraphicsSettings.EnableGpuMiniMapLayer),
            nameof(GraphicsSettings.EnableGpuHudStaticLayer),
            nameof(GraphicsSettings.EnableOverlayPboUpload)
        };

        public static bool GpuFeatureRequested(string key, bool configured) =>
            configured || (ValidProfile && Current.Graphics.EnableGpuAutoActivation &&
                Array.IndexOf(AutoGpuKeys, key) >= 0 && !ExplicitStartupFields.Contains("Graphics." + key));

        public static string GpuFeaturePolicy(string key, bool configured) =>
            ExplicitStartupFields.Contains("Graphics." + key) ? (configured ? "explicit-on" : "explicit-off") :
                GpuFeatureRequested(key, configured) ? "auto" : "off";

        // Existing settings UI does not edit these switches. Preserve absent
        // auto keys when saving unrelated HUD/layout settings. Explicit false
        // stays false, and an explicitly changed true is written.
        private static string SerializeWithAutoIntent()
        {
            string json = UiLayoutDefaults.SerializePersonal(Pending, Options);
            var root = System.Text.Json.Nodes.JsonNode.Parse(json).AsObject();
            if (ValidProfile && root["Graphics"] is System.Text.Json.Nodes.JsonObject graphics)
                foreach (string key in AutoGpuKeys)
                    if (!ExplicitStartupFields.Contains("Graphics." + key) &&
                        graphics[key] is System.Text.Json.Nodes.JsonValue value &&
                        value.TryGetValue<bool>(out bool enabled) && !enabled)
                        graphics.Remove(key);
            return root.ToJsonString(Options);
        }

        public static bool TrySave(out string error)
        {
            string temp = ConfigPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath));
                File.WriteAllText(temp, SerializeWithAutoIntent());
                File.Move(temp, ConfigPath, true); error = null; return true;
            }
            catch (Exception ex) { error = ex.Message; return false; }
            finally { try { if (File.Exists(temp)) File.Delete(temp); } catch { } }
        }
    }
}
