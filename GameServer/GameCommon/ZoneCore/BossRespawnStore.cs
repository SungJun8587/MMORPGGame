using System;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Game.ZoneCore;

// One authoritative zone process per state directory. Keep this directory across deployments.
internal static class BossRespawnStore
{
    private static string Root => Path.Combine(AppContext.BaseDirectory, "BossRespawnState");

    internal static string Key(string group, uint slot) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            group + ":" + slot.ToString(CultureInfo.InvariantCulture))));

    internal static long Remaining(string key)
    {
        string path = Path.Combine(Root, key + ".txt");
        string value;
        try { value = File.ReadAllText(path); }
        catch (FileNotFoundException) { return 0; }
        catch (DirectoryNotFoundException) { return 0; }
        long due = long.Parse(value, CultureInfo.InvariantCulture);
        if (due < 0 || due > 253402300799999L)
            throw new InvalidDataException("Invalid boss respawn deadline: " + path);
        return Math.Max(0L, due - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    internal static void Save(string key, long due)
    {
        Directory.CreateDirectory(Root);
        string path = Path.Combine(Root, key + ".txt");
        string temp = path + ".tmp";
        byte[] bytes = Encoding.UTF8.GetBytes(due.ToString(CultureInfo.InvariantCulture));
        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write,
            FileShare.None, 4096, FileOptions.WriteThrough))
        {
            stream.Write(bytes);
            stream.Flush(true);
        }
        File.Move(temp, path, true);
    }
}
