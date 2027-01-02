using System;
using System.IO;
using System.Text.Json;
using global::Core.Util;

namespace GameViewer.Core.Config;

// Application profile owns paths; engine diagnostics still control sampling.
public sealed class ViewerLoggingSettings
{
    public LogSettings Common { get; private set; }
    public bool FrameEnabled { get; private set; } = true;
    public bool NetworkEnabled { get; private set; }
    public bool CrashEnabled { get; private set; } = true;
    public string FrameDirectory { get; private set; }
    public int FrameMaxFileSizeMB { get; private set; } = 100;
    public int FrameRetentionDays { get; private set; } = 7;
    public int FrameMaxTotalSizeMB { get; private set; } = 1024;
    public string FrameFallbackDirectory { get; private set; }
    public static ViewerLoggingSettings Current { get; private set; } = Read(default);

    public static ViewerLoggingSettings Read(JsonElement section)
    {
        string legacy = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GameViewer", "Logs");
        var defaults = new LogSettings { Directory = legacy, ConsoleEnabled = false, MinimumLevel = LogType.Info, Async = true };
        var result = new ViewerLoggingSettings { Common = defaults, FrameDirectory = legacy };
        if (section.ValueKind == JsonValueKind.Undefined) return result;
        if (section.ValueKind != JsonValueKind.Object) throw new JsonException("Logging must be an object.");
        result.Common = LogSettings.Read(JsonSerializer.SerializeToElement(new { Logging = section }), defaults);
        result.FrameMaxFileSizeMB = result.Common.MaxFileSizeMB;
        string frame = "Frame";
        foreach (var property in section.EnumerateObject())
        {
            if (property.Name.Equals("FrameEnabled", StringComparison.OrdinalIgnoreCase)) result.FrameEnabled = property.Value.GetBoolean();
            if (property.Name.Equals("NetworkEnabled", StringComparison.OrdinalIgnoreCase)) result.NetworkEnabled = property.Value.GetBoolean();
            if (property.Name.Equals("CrashEnabled", StringComparison.OrdinalIgnoreCase)) result.CrashEnabled = property.Value.GetBoolean();
            if (property.Name.Equals("FrameMaxFileSizeMB", StringComparison.OrdinalIgnoreCase)) result.FrameMaxFileSizeMB = property.Value.GetInt32();
            if (property.Name.Equals("FrameRetentionDays", StringComparison.OrdinalIgnoreCase)) result.FrameRetentionDays = property.Value.GetInt32();
            if (property.Name.Equals("FrameMaxTotalSizeMB", StringComparison.OrdinalIgnoreCase)) result.FrameMaxTotalSizeMB = property.Value.GetInt32();
            if (property.Name.Equals("FrameDirectory", StringComparison.OrdinalIgnoreCase)) frame = property.Value.GetString() ?? throw new JsonException("FrameDirectory must be a path.");
        }
        if (result.FrameMaxFileSizeMB < 0 || result.FrameRetentionDays < 0 || result.FrameMaxTotalSizeMB < 0)
            throw new JsonException("Frame logging limits cannot be negative.");
        if (result.Common.Enabled && result.Common.FileEnabled)
        {
            result.FrameDirectory = LogPathResolver.Resolve(frame, LogPathResolver.Resolve(result.Common.Directory));
            if (!string.IsNullOrWhiteSpace(result.Common.FallbackDirectory))
                result.FrameFallbackDirectory = Path.Combine(LogPathResolver.Resolve(result.Common.FallbackDirectory), "Frame");
        }
        return result;
    }

    public bool WriteFrames => Common.Enabled && Common.FileEnabled && FrameEnabled;
    public static void Configure(JsonElement section) => Current = Read(section);
}
