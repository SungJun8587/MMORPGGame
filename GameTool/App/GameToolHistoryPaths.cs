using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Game.Tool;

/// <summary>Shared, project-scoped history location for existing audit and diagnostic UIs.</summary>
internal static class GameToolHistoryPaths
{
    internal static string ForProject(string category, string projectRoot)
    {
        if (string.IsNullOrWhiteSpace(projectRoot))
            throw new ArgumentException("Project path is required.", nameof(projectRoot));
        if (category != "WorldAuditHistory" && category != "DiagnosticHistory")
            throw new ArgumentOutOfRangeException(nameof(category));
        // Match the pre-existing history key to preserve older reports.
        string canonical = Path.GetFullPath(projectRoot).TrimEnd(Path.DirectorySeparatorChar).ToUpperInvariant();
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)))[..16];
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MMORPGGame", "GameTool", category, key);
    }
}
