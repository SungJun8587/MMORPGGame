using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Core.Util;

/// <summary>Application-owned logging configuration. Apply once during startup.</summary>
public sealed class LogSettings
{
    public bool Enabled { get; set; } = true;
    public string Directory { get; set; } = "Logs";
    public LogType MinimumLevel { get; set; } = LogType.Debug;
    public bool FileEnabled { get; set; } = true;
    public bool ConsoleEnabled { get; set; } = true;
    public bool DebugOutputEnabled { get; set; }
    public bool Async { get; set; } = true;
    public LogFileFormat FileFormat { get; set; } = LogFileFormat.Daily;
    public int MaxFileSizeMB { get; set; } = 100;
    public bool AutoCleanup { get; set; }
    public int RetentionDays { get; set; } = 30;
    public int ErrorRetentionDays { get; set; } = 90;
    public int MaxTotalSizeMB { get; set; } = 0;
    public int CleanupIntervalMinutes { get; set; } = 60;
    public string? FallbackDirectory { get; set; }

    public LogOutput GetOutput() => !Enabled ? LogOutput.None :
        (FileEnabled ? LogOutput.File : LogOutput.None) |
        (ConsoleEnabled ? LogOutput.Console : LogOutput.None) |
        (DebugOutputEnabled ? LogOutput.DebugOutput : LogOutput.None);

    public void Validate()
    {
        if (MinimumLevel < LogType.Debug || MinimumLevel >= LogType.MaxNum)
            throw new ArgumentOutOfRangeException(nameof(MinimumLevel));
        if (!Enum.IsDefined(FileFormat)) throw new ArgumentOutOfRangeException(nameof(FileFormat));
        if (RetentionDays < 0 || ErrorRetentionDays < 0 || MaxTotalSizeMB < 0 || CleanupIntervalMinutes < 1 || CleanupIntervalMinutes > 1440)
            throw new ArgumentOutOfRangeException("Logging retention settings");
        if (MaxFileSizeMB < 0) throw new ArgumentOutOfRangeException(nameof(MaxFileSizeMB));
        if (Enabled && FileEnabled && string.IsNullOrWhiteSpace(Directory))
            throw new ArgumentException("Logging.Directory is required.");
    }

    /// <summary>Read an optional Logging section; missing section preserves caller defaults.</summary>
    public static LogSettings Read(JsonElement root, LogSettings? defaults = null)
    {
        var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        options.Converters.Add(new JsonStringEnumConverter(null, false));
        var merged = System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(defaults ?? new LogSettings(), options))!.AsObject();
        foreach (var property in root.EnumerateObject())
        {
            if (!property.Name.Equals("Logging", StringComparison.OrdinalIgnoreCase)) continue;
            foreach (var field in property.Value.EnumerateObject())
            {
                string key = field.Name;
                foreach (var existing in merged)
                    if (existing.Key.Equals(key, StringComparison.OrdinalIgnoreCase)) { key = existing.Key; break; }
                merged[key] = System.Text.Json.Nodes.JsonNode.Parse(field.Value.GetRawText());
            }
        }
        var result = merged.Deserialize<LogSettings>(options) ?? throw new JsonException("Invalid Logging section.");
        result.Validate();
        return result;
    }
}
