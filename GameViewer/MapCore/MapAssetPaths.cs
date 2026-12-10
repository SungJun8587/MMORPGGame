using System;
using System.IO;

namespace Game.MapCore;

public static class MapAssetPaths
{
    public static string Resolve(string dataDir)
    {
        string legacy = Path.Combine(dataDir, "Maps");
        var data = new DirectoryInfo(Path.GetFullPath(dataDir));
        if (data.Name.Equals("GameData", StringComparison.OrdinalIgnoreCase) &&
            data.Parent != null)
        {
            string split = Path.Combine(data.Parent!.FullName, "GameViewer", "Assets", "Maps");
            if (Directory.Exists(split)) return split;
        }
        string deployed = Path.Combine(AppContext.BaseDirectory, "Assets", "Maps");
        if (Directory.Exists(deployed) && !File.Exists(Path.Combine(legacy, "Atlas.json"))) return deployed;
        return legacy;
    }
}
