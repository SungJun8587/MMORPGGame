using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using Core.Util;

namespace Game.Tool;

internal static class ToolLogPaths
{
    private static readonly string Legacy = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MMORPGGame", "GameTool");
    private static readonly string Config = Path.Combine(AppContext.BaseDirectory, "Config", "GameTool.json");
    internal static LogSettings Settings { get; } = Load();
    private static LogSettings Load()
    {
        var defaults = new LogSettings { Directory = Path.Combine(Legacy, "Logs"), ConsoleEnabled = false, MinimumLevel = LogType.Info };
        if (!File.Exists(Config)) return defaults;
        try { using var doc = JsonDocument.Parse(File.ReadAllText(Config)); return LogSettings.Read(doc.RootElement, defaults); }
        catch (Exception ex) { Console.Error.WriteLine("Invalid GameTool logging configuration: " + ex.Message); return new LogSettings { Enabled = false, Directory = defaults.Directory }; }
    }
    internal static bool WriteFiles => Settings.Enabled && Settings.FileEnabled;
    internal static string Folder(string category) => Path.Combine(LogPathResolver.Resolve(Settings.Directory), category);
    internal static string Execution => File.Exists(Config) ? Folder("Execution") : Path.Combine(Legacy, "ExecutionLogs");
    internal static IEnumerable<string> CategoryFolders(string category)
    {
        yield return category == "Execution" ? Execution : category == "Error" ? Error : Folder(category);
        if (!string.IsNullOrWhiteSpace(Settings.FallbackDirectory))
            yield return Path.Combine(LogPathResolver.Resolve(Settings.FallbackDirectory), category);
    }
    internal static IEnumerable<string> ExecutionFiles() => CategoryFolders("Execution").Distinct(StringComparer.OrdinalIgnoreCase)
        .Where(Directory.Exists).SelectMany(dir => Directory.EnumerateFiles(dir, "*.log",
            new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true }).Take(5000));
    internal static StreamWriter? OpenNew(string category, string name, Encoding encoding)
    {
        if (!WriteFiles) return null;
        foreach (string folder in CategoryFolders(category).Distinct(StringComparer.OrdinalIgnoreCase))
            try
            {
                Directory.CreateDirectory(folder);
                var stream = new FileStream(Path.Combine(folder, name), FileMode.CreateNew, FileAccess.Write, FileShare.Read);
                try { return new StreamWriter(stream, encoding); }
                catch { stream.Dispose(); throw; }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is NotSupportedException)
            { System.Diagnostics.Trace.WriteLine("GameTool log: " + ex.Message); }
        return null;
    }
    internal static string Error => File.Exists(Config) ? Folder("Error") : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GameTool", "Logs");
}
