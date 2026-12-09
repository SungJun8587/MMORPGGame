using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using Game.MapCore;
using GameViewer.Core.Maps;

namespace GameViewer.App.Render
{
    // Optional, disposable cache; never authoritative game data.
    internal static class TerrainDiskCache
    {
        private static readonly object Gate = new object();
        private const long Limit = 512L * 1024 * 1024;
        private const int Header = 32;
        private static string Root => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GameViewer", "TerrainCache-v1");

        internal static string Fingerprint(MapFile map, Dictionary<ushort, int[]> pixels, int tilePx)
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            void Add(int n) => hash.AppendData(BitConverter.GetBytes(n));
            // Module IDs invalidate cached output after renderer/core rebuilds.
            hash.AppendData(typeof(MapBaker).Module.ModuleVersionId.ToByteArray());
            hash.AppendData(typeof(MapFile).Module.ModuleVersionId.ToByteArray());
            hash.AppendData(typeof(TerrainDiskCache).Module.ModuleVersionId.ToByteArray());
            Add(map.Version); Add(unchecked((int)map.ZoneId)); Add(map.Width); Add(map.Height);
            Add(BitConverter.SingleToInt32Bits(map.TileSize)); Add(tilePx); Add(MapBaker.ChunkTiles);
            var tiles = new byte[checked(map.Tiles.Length * 2)];
            Buffer.BlockCopy(map.Tiles, 0, tiles, 0, tiles.Length); hash.AppendData(tiles);
            Add(map.TileDefs.Count);
            foreach (var d in map.TileDefs)
            {
                Add(d.Id); Add(d.Color); Add(d.Priority); Add(d.Blend ? 1 : 0); Add(d.Blocked ? 1 : 0);
                if (!pixels.TryGetValue(d.Id, out var p) || p == null) { Add(-1); continue; }
                Add(p.Length); var bytes = new byte[checked(p.Length * 4)];
                Buffer.BlockCopy(p, 0, bytes, 0, bytes.Length); hash.AppendData(bytes);
            }
            return Convert.ToHexString(hash.GetHashAndReset());
        }

        internal static int[] GetOrBake(string key, int cx, int cy, int count, Func<int[]> bake)
        {
            string path = null;
            try
            {
                path = Path.Combine(Root, $"{key}_{cx}_{cy}.bin");
                lock (Gate)
                {
                    if (File.Exists(path))
                    {
                        using var stream = File.OpenRead(path);
                        if (stream.Length == Header + count * 4L)
                        {
                            var digest = new byte[Header]; var bytes = new byte[checked(count * 4)];
                            stream.ReadExactly(digest); stream.ReadExactly(bytes);
                            if (CryptographicOperations.FixedTimeEquals(digest, SHA256.HashData(bytes)))
                            {
                                var result = new int[count]; Buffer.BlockCopy(bytes, 0, result, 0, bytes.Length);
                                try { File.SetLastWriteTimeUtc(path, DateTime.UtcNow); } catch { }
                                return result;
                            }
                        }
                    }
                }
            }
            catch (Exception) { /* Cache failure must not prevent rendering. */ }
            var fresh = bake();
            if (path == null || fresh.Length != count) return fresh;
            string temp = null;
            try
            {
                lock (Gate)
                {
                    Directory.CreateDirectory(Root);
                    var bytes = new byte[checked(count * 4)]; Buffer.BlockCopy(fresh, 0, bytes, 0, bytes.Length);
                    var files = new DirectoryInfo(Root).GetFiles("*.bin").OrderBy(f => f.LastWriteTimeUtc).ToArray();
                    long total = files.Sum(f => f.Length);
                    foreach (var f in files)
                    {
                        if (total + bytes.Length + Header <= Limit) break;
                        long size = f.Length; f.Delete(); total -= size;
                    }
                    temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    { stream.Write(SHA256.HashData(bytes)); stream.Write(bytes); }
                    File.Move(temp, path, true);
                }
            }
            catch (Exception) { /* Read-only/full disk: retain freshly baked pixels. */ }
            finally { if (temp != null) try { File.Delete(temp); } catch { } }
            return fresh;
        }
    }
}
