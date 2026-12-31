using System;
using System.IO;

namespace Game.ZoneCommon;

// Directory identity is deliberately conservative. A junction/symlink can alias another
// channel's recovery path. Only explicit runtime preparation creates directories.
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

    // Legacy evidence must not be hidden by switching to a scoped directory.
    public static void VerifyLegacyZoneEmpty(string path) => VerifyZoneInventory(path, false);

    private static void VerifyZoneInventory(string path, bool allowPeerLock)
    {
        VerifyNoAlias(path);
        if (!Directory.Exists(path)) return;
        foreach (string entry in Directory.EnumerateFileSystemEntries(path))
        {
            var attributes = File.GetAttributes(entry);
            if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                throw new InvalidOperationException("Legacy Zone recovery contains an unsafe entry.");
            if (string.Equals(Path.GetFileName(entry), "recovery.lock", StringComparison.OrdinalIgnoreCase))
            {
                if (!allowPeerLock) { using var handle = new FileStream(entry, FileMode.Open, FileAccess.Read, FileShare.None); }
                continue;
            }
            if (!string.Equals(Path.GetExtension(entry), ".resolved", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Legacy Zone recovery evidence retained; offline inspection required.");
        }
    }

    // Inspect every prior channel, not just the selected destination. Unknown entries
    // are evidence, not disposable files. No directory is created or removed.
    public static void VerifyScopedInventory(string root, TopologyScope? concurrentFixtureScope = null)
    {
        VerifyNoAlias(root);
        if (!Directory.Exists(root)) return;
        foreach (string group in Directory.EnumerateFileSystemEntries(root))
        {
            VerifyScopeDirectory(group, "Group-", true);
            foreach (string channel in Directory.EnumerateFileSystemEntries(group))
            {
                VerifyScopeDirectory(channel, "Channel-", true);
                foreach (string server in Directory.EnumerateFileSystemEntries(channel))
                {
                    if (Path.GetFileName(server).StartsWith("Gateway-", StringComparison.Ordinal))
                    {
                        VerifyScopeDirectory(server, "Gateway-", false);
                        // Reserved path only: no journal writer/replay is authorized.
                        VerifyGatewayReservation(server);
                    }
                    else
                    {
                        VerifyScopeDirectory(server, "Zone-", false);
                        // Only the fixture may observe the known peer route's held lock.
                        // All other files and the selected route lock remain strictly checked.
                        bool peer = concurrentFixtureScope != null &&
                            Path.GetFileName(server) == "Zone-1" &&
                            ((Path.GetFileName(group) == "Group-01" && (Path.GetFileName(channel) is "Channel-01" or "Channel-02")) ||
                             (Path.GetFileName(group) == "Group-02" && Path.GetFileName(channel) == "Channel-01")) &&
                            !string.Equals(channel, concurrentFixtureScope.ChannelRecoveryRoot(root), StringComparison.OrdinalIgnoreCase);
                        VerifyZoneInventory(server, peer);
                    }
                }
            }
        }
    }

    private static void VerifyScopeDirectory(string path, string prefix, bool padded)
    {
        string name = Path.GetFileName(path);
        if (!name.StartsWith(prefix, StringComparison.Ordinal) ||
            !int.TryParse(name.Substring(prefix.Length), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out int id) || id <= 0 ||
            name != prefix + id.ToString(padded ? "D2" : "D", System.Globalization.CultureInfo.InvariantCulture))
            throw new InvalidOperationException("Unknown scoped recovery entry; offline inspection required.");
        VerifyNoAlias(path);
    }

    // Called only after topology and legacy checks succeed, never in preview.
    // No files are moved, deleted or replayed. Local checks are not an external fence.
    public static void PrepareZoneDirectory(string root, TopologyScope scope, uint zoneId, bool concurrentFixture = false)
    {
        if (!Path.IsPathFullyQualified(root))
            throw new InvalidOperationException("Scoped recovery root must be absolute.");
        VerifyScopedInventory(root, concurrentFixture ? scope : null);
        string target = scope.ZoneRecoveryDirectory(root, zoneId);
        VerifyNoAlias(target);
        Directory.CreateDirectory(target);
        VerifyNoAlias(target);
        VerifyScopedInventory(root, concurrentFixture ? scope : null);
    }

    public static void VerifyGatewayReservation(string path)
    {
        VerifyNoAlias(path);
        if (!Directory.Exists(path)) return;
        using var entries = Directory.EnumerateFileSystemEntries(path).GetEnumerator();
        if (entries.MoveNext())
            throw new InvalidOperationException("Gateway journal evidence retained; offline inspection required.");
    }

    // Reserve an empty route-specific directory. Never touch the legacy journal,
    // never set PlayerJournalPath, and never enable write-behind in split mode.
    public static void PrepareGatewayDirectory(string root, TopologyScope scope, bool concurrentFixture = false)
    {
        if (!Path.IsPathFullyQualified(root))
            throw new InvalidOperationException("Scoped recovery root must be absolute.");
        VerifyScopedInventory(root, concurrentFixture ? scope : null);
        string target = scope.GatewayRecoveryDirectory(root);
        VerifyGatewayReservation(target);
        Directory.CreateDirectory(target);
        VerifyScopedInventory(root, concurrentFixture ? scope : null);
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
