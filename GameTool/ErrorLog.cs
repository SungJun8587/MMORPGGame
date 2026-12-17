using System;
using System.IO;
using System.Text;

namespace Game.MapEditor;

internal static class ErrorLog
{
    internal static string? Write(Exception error)
    {
        try
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GameTool", "Logs");
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, $"GameTool-{DateTime.UtcNow:yyyyMMdd-HHmmss-fffffff}-{Guid.NewGuid():N}.error.log");
            File.WriteAllText(path, DateTimeOffset.Now.ToString("O") + Environment.NewLine + error, new UTF8Encoding(true));
            return path;
        }
        catch { return null; }
    }
}
