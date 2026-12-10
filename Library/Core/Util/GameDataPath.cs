using System;
using System.IO;

namespace Core.Util;

public static class GameDataPath
{
    public static string Resolve(string path, bool preferExecutable = false)
    {
        if (string.IsNullOrEmpty(path) || Path.IsPathRooted(path)) return path;
        if (!string.Equals(path, "GameData", StringComparison.OrdinalIgnoreCase))
            return Path.GetFullPath(path);
        string local = Path.GetFullPath(path);
        string deployed = Path.Combine(AppContext.BaseDirectory, path);
        bool Valid(string p) => File.Exists(Path.Combine(p, "Hero.json"));
        if (preferExecutable && Valid(deployed)) return deployed;
        if (Valid(local)) return local;
        if (Valid(deployed)) return deployed;
        foreach (string start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
            for (var dir = new DirectoryInfo(start); dir != null; dir = dir.Parent)
            {
                string candidate = Path.Combine(dir.FullName, path);
                if (Valid(candidate)) return candidate;
            }
        return local;
    }
}
