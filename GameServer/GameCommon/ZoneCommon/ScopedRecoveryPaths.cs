using System;
using System.IO;

namespace Game.ZoneCommon;

// Directory identity is deliberately conservative. A junction/symlink can alias another
// channel's recovery path. Never automatically create or migrate evidence here.
public static class ScopedRecoveryPaths
{
    public static void VerifyDistinct(string legacy, string scoped)
    {
        string a = Path.TrimEndingDirectorySeparator(Path.GetFullPath(legacy));
        string b = Path.TrimEndingDirectorySeparator(Path.GetFullPath(scoped));
        if (Within(a,b) || Within(b,a))
            throw new InvalidOperationException("Scoped and legacy recovery directories overlap.");
        VerifyNoAlias(a);
        VerifyNoAlias(b);
    }

    private static bool Within(string parent, string path) =>
        string.Equals(parent,path,StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(Path.EndsInDirectorySeparator(parent) ? parent : parent+Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);

    public static void VerifyNoAlias(string path)
    {
        for (DirectoryInfo? d = new DirectoryInfo(Path.GetFullPath(path)); d != null; d = d.Parent)
        {
            try
            {
                var attributes = File.GetAttributes(d.FullName);
                if ((attributes & FileAttributes.ReparsePoint) != 0 || (attributes & FileAttributes.Directory) == 0)
                    throw new InvalidOperationException("Recovery path contains a reparse point or non-directory.");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }
}
