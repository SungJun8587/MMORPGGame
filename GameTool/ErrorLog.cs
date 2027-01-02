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
            if (!Game.Tool.ToolLogPaths.WriteFiles) return null;
            string name = $"GameTool-{DateTime.UtcNow:yyyyMMdd-HHmmss-fffffff}-{Guid.NewGuid():N}.error.log";
            using var writer = Game.Tool.ToolLogPaths.OpenNew("Error", name, new UTF8Encoding(true));
            if (writer == null) return null;
            writer.WriteLine(DateTimeOffset.Now.ToString("O") + Environment.NewLine + error);
            return (writer.BaseStream as FileStream)?.Name;
        }
        catch { return null; }
    }
}
