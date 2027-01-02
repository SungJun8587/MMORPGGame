using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Core.Util;

namespace Game.Tool;

internal static class UnifiedLogPaths
{
    internal static string? Repository()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "GameTool", "GameTool.csproj"))) return dir.FullName;
        return null;
    }

    internal static bool TryProperty(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.ValueKind == JsonValueKind.Object)
            foreach (var pair in obj.EnumerateObject())
                if (pair.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) { value = pair.Value; return true; }
        value = default; return false;
    }

    internal static string LegacyFrame => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GameViewer", "Logs");
    internal static IEnumerable<string> FrameFolders(string? root)
    {
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (root != null)
            foreach (string build in new[] { "Release", "Debug" })
            {
                string executable = Path.Combine(root, "GameViewer", "Bin", build);
                foreach (string profile in new[] { "GameViewer.json", "GameViewer.Direct.json" })
                    foreach (string config in new[] { Path.Combine(executable, "Config", profile), Path.Combine(root, "GameViewer", "Config", profile) })
                        if (File.Exists(config))
                            try
                            {
                                using var doc = JsonDocument.Parse(File.ReadAllText(config), new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
                                if (!TryProperty(doc.RootElement, "Logging", out var logging)) continue;
                                var settings = LogSettings.Read(doc.RootElement, new LogSettings { Directory = LegacyFrame });
                                if (!settings.Enabled || !settings.FileEnabled) continue;
                                if (TryProperty(logging, "FrameEnabled", out var enabled) && !enabled.GetBoolean()) continue;
                                string frame = TryProperty(logging, "FrameDirectory", out var f) ? f.GetString() ?? "Frame" : "Frame";
                                folders.Add(LogPathResolver.Resolve(frame, LogPathResolver.Resolve(settings.Directory, executable)));
                                if (!string.IsNullOrWhiteSpace(settings.FallbackDirectory))
                                    folders.Add(Path.Combine(LogPathResolver.Resolve(settings.FallbackDirectory, executable), "Frame"));
                            }
                            catch (Exception ex) { System.Diagnostics.Trace.WriteLine("Frame config: " + ex.Message); }
            }
        folders.Add(LegacyFrame); // historical logs remain discoverable
        return folders;
    }

    internal static IEnumerable<string> FrameFiles(string? root)
    {
        var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true };
        return FrameFolders(root).Where(Directory.Exists)
            .SelectMany(dir => Directory.EnumerateFiles(dir, "frame-*.log", options).Take(8192)).Distinct(StringComparer.OrdinalIgnoreCase);
    }

    internal static string? LatestFrame(string? root)
    {
        try { return FrameFiles(root).OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault(); }
        catch (Exception ex) { System.Diagnostics.Trace.WriteLine("Frame lookup: " + ex.Message); return null; }
    }

    internal static IEnumerable<IncidentAnalysisService.Source> ConfiguredSources(string root)
    {
        var result = new List<IncidentAnalysisService.Source>();
        foreach (string build in new[] { "Release", "Debug" })
            foreach (string app in new[] { "GameServer", "GameViewer" })
            {
                foreach (string executable in app == "GameServer"
                    ? new[] { Path.Combine(root, app, "Bin", build), Path.Combine(root, app, "PatchServer", "bin", build) }
                    : new[] { Path.Combine(root, app, "Bin", build) })
                {
                    string name = app == "GameServer" ? "ServerDefaults.json" : "GameViewer.json";
                    foreach (string profile in app == "GameViewer" ? new[] { name, "GameViewer.Direct.json" } : new[] { name })
                    foreach (string config in new[] { Path.Combine(executable, "Config", profile), Path.Combine(root, app, "Config", profile) })
                    {
                        if (!File.Exists(config)) continue;
                        try
                        {
                            using var doc = JsonDocument.Parse(File.ReadAllText(config));
                            if (!TryProperty(doc.RootElement, "Logging", out _)) continue;
                            var common = LogSettings.Read(doc.RootElement);
                            void Add(LogSettings s)
                            {
                                if (!string.IsNullOrWhiteSpace(s.Directory)) result.Add(new(app, LogPathResolver.Resolve(s.Directory, executable), true, "*.log"));
                                if (!string.IsNullOrWhiteSpace(s.FallbackDirectory)) result.Add(new(app + " 대체", LogPathResolver.Resolve(s.FallbackDirectory, executable), true, "*.log"));
                            }
                            Add(common);
                            if (app == "GameServer")
                                foreach (string role in new[] { "AccountServer", "GatewayServer", "ZoneServer", "PatchServer" })
                                    if (TryProperty(doc.RootElement, role, out var section)) Add(LogSettings.Read(section, common));
                        }
                        catch (Exception ex) { System.Diagnostics.Trace.WriteLine("Log config: " + ex.Message); }
                    }
                }
            }
        return result.Concat(FrameFolders(root).Select(dir => new IncidentAnalysisService.Source("프레임", dir, false, "frame-*.log")))
            .DistinctBy(s => (s.Directory.ToUpperInvariant(), s.Pattern));
    }
}
