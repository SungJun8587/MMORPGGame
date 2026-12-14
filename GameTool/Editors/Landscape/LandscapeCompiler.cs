using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Drawing2D;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using Game.MapCore;

namespace Game.Tool;

// Shared by the editor and command line; does not own the input bitmap.
internal static class LandscapeCompiler
{
    public static int Compile(Bitmap source, LandscapeRegion region, string output, bool incremental = false, IProgress<int>? progress = null, IProgress<string>? details = null)
    {
        region.Validate();
        if (source.Width != region.Width * region.PixelsPerUnit ||
            source.Height != region.Height * region.PixelsPerUnit)
            throw new InvalidDataException("Image dimensions must match region width/height times PPU.");
        // Recompute sparse metadata from source pixels on every build.
        var manifest = new LandscapeRegion { X = region.X, Y = region.Y,
            Width = region.Width, Height = region.Height, PixelsPerUnit = region.PixelsPerUnit };
        string target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(output));
        string parent = Path.GetDirectoryName(target) ?? throw new IOException("Cannot use a drive root.");
        if (Directory.Exists(target) && (File.GetAttributes(target) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Linked output folder is not supported.");
        BuildManifest? previous = null;
        if (Directory.Exists(target) && Directory.GetFileSystemEntries(target).Length != 0)
        {
            if (!incremental) throw new IOException("Choose a new or empty output folder, or enable incremental build.");
            previous = ReadOwnedBuild(target, manifest);
        }
        var next = new BuildManifest { X = manifest.X, Y = manifest.Y, Width = manifest.Width,
            Height = manifest.Height, Ppu = manifest.PixelsPerUnit };
        int reused = 0, rebuilt = 0;
        Directory.CreateDirectory(parent);
        string stage = Path.Combine(parent, ".landscape-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        try
        {
            var empty = new List<int>();
            string lodDir = Path.Combine(stage, "LOD");
            Directory.CreateDirectory(lodDir);
            for (int i = 0; i < manifest.Count; i++)
            {
                progress?.Report(i);
                int x = i % manifest.Columns * LandscapeLayout.ChunkPixels;
                int y = i / manifest.Columns * LandscapeLayout.ChunkPixels;
                var rect = new Rectangle(x, y, Math.Min(LandscapeLayout.ChunkPixels, source.Width - x),
                    Math.Min(LandscapeLayout.ChunkPixels, source.Height - y));
                using var chunk = source.Clone(rect, PixelFormat.Format32bppArgb);
                string pixelHash = PixelHash(chunk);
                if (IsTransparent(chunk)) { empty.Add(i); continue; }
                string oldFull = manifest.ChunkPath(target, i);
                string oldLod = manifest.ChunkPath(Path.Combine(target, "LOD"), i);
                if (previous != null && previous.Chunks.TryGetValue(i, out var old) &&
                    old != null && old.Pixels == pixelHash && Matches(oldFull, old.Full) && Matches(oldLod, old.Lod))
                {
                    File.Copy(oldFull, manifest.ChunkPath(stage, i));
                    File.Copy(oldLod, manifest.ChunkPath(lodDir, i));
                    if (!Matches(manifest.ChunkPath(stage, i), old.Full) || !Matches(manifest.ChunkPath(lodDir, i), old.Lod))
                        throw new IOException("Source output changed during copy.");
                    next.Chunks.Add(i, old);
                    reused++;
                    continue;
                }
                rebuilt++;
                string path = manifest.ChunkPath(stage, i);
                chunk.Save(path, ImageFormat.Png);
                using var check = new Bitmap(path);
                if (!manifest.ValidSize(i, check.Width, check.Height))
                    throw new InvalidDataException("Invalid output chunk: " + path);
                string lodPath = manifest.ChunkPath(lodDir, i);
                int lw = (chunk.Width + 3) / 4, lh = (chunk.Height + 3) / 4;
                using (var lod = new Bitmap(lw, lh, PixelFormat.Format32bppPArgb))
                {
                    using (var g = Graphics.FromImage(lod))
                    using (var attributes = new ImageAttributes())
                    {
                        g.CompositingMode = CompositingMode.SourceCopy;
                        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        g.PixelOffsetMode = PixelOffsetMode.Half;
                        attributes.SetWrapMode(WrapMode.TileFlipXY);
                        g.DrawImage(chunk, new Rectangle(0, 0, lw, lh), 0, 0,
                            chunk.Width, chunk.Height, GraphicsUnit.Pixel, attributes);
                    }
                    lod.Save(lodPath, ImageFormat.Png);
                }
                using var lodCheck = new Bitmap(lodPath);
                if (lodCheck.Width != lw || lodCheck.Height != lh)
                    throw new InvalidDataException("Invalid LOD: " + lodPath);
                next.Chunks.Add(i, new ChunkRecord { Pixels = pixelHash, Full = FileHash(path), Lod = FileHash(lodPath) });
            }
            manifest.EmptyChunks = empty.ToArray();
            manifest.Save(stage);
            // Publish only after every output has been written and checked.
            File.WriteAllText(Path.Combine(stage, "BuildManifest.json"), JsonSerializer.Serialize(next,
                new JsonSerializerOptions { WriteIndented = true }));
            string backup = target + ".backup-" + Guid.NewGuid().ToString("N");
            if (Directory.Exists(target))
            {
                if (previous != null) ReadOwnedBuild(target, manifest);
                else if (Directory.GetFileSystemEntries(target).Length != 0) throw new IOException("Output changed during build.");
                Directory.Move(target, backup);
            }
            try { Directory.Move(stage, target); }
            catch { if (Directory.Exists(backup) && !Directory.Exists(target)) Directory.Move(backup, target); throw; }
            // Keep previous nonempty build for recovery; never delete user data automatically.
            if (Directory.Exists(backup) && previous == null) Directory.Delete(backup, false);
            progress?.Report(manifest.Count);
            details?.Report($"재사용 {reused}, 재생성 {rebuilt}, 빈 청크 {empty.Count} | 백업: {(Directory.Exists(backup) ? backup : "없음")}");
            Console.WriteLine($"Reused: {reused}, rebuilt: {rebuilt}, empty: {empty.Count}");
            if (Directory.Exists(backup)) Console.WriteLine("Previous build backup: " + backup);
            return manifest.Count - empty.Count;
        }
        finally { if (Directory.Exists(stage)) Directory.Delete(stage, true); }
    }

    public sealed class BuildManifest
    {
        public int Version { get; set; } = 1;
        public int X { get; set; }
        public int Y { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public int Ppu { get; set; }
        public Dictionary<int, ChunkRecord> Chunks { get; set; } = new();
    }
    public sealed class ChunkRecord
    {
        public string Pixels { get; set; } = "";
        public string Full { get; set; } = "";
        public string Lod { get; set; } = "";
    }
    private static BuildManifest ReadOwnedBuild(string target, LandscapeRegion region)
    {
        string path = Path.Combine(target, "BuildManifest.json");
        if (!File.Exists(path)) throw new IOException("Incremental build requires compiler-owned BuildManifest.json; use a new folder.");
        var m = JsonSerializer.Deserialize<BuildManifest>(File.ReadAllText(path)) ?? throw new InvalidDataException("Invalid build manifest.");
        if (m.Version != 1 || m.X != region.X || m.Y != region.Y || m.Width != region.Width ||
            m.Height != region.Height || m.Ppu != region.PixelsPerUnit || m.Chunks == null)
            throw new InvalidDataException("Build geometry or version changed; use a new folder.");
        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Landscape.json", "BuildManifest.json", "LOD" };
        var lodAllowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in m.Chunks)
        {
            if (pair.Key < 0 || pair.Key >= region.Count || pair.Value == null) throw new InvalidDataException("Invalid chunk record.");
            string name = Path.GetFileName(region.ChunkPath(target, pair.Key));
            allowed.Add(name); lodAllowed.Add(name);
        }
        CheckEntries(target, allowed, true);
        string lod = Path.Combine(target, "LOD");
        if (Directory.Exists(lod)) CheckEntries(lod, lodAllowed, false);
        return m;
    }
    private static void CheckEntries(string directory, HashSet<string> allowed, bool root)
    {
        if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) throw new IOException("Linked output folder is not supported.");
        foreach (string entry in Directory.EnumerateFileSystemEntries(directory))
        {
            string name = Path.GetFileName(entry);
            if (!allowed.Contains(name) || (File.GetAttributes(entry) & FileAttributes.ReparsePoint) != 0 ||
                Directory.Exists(entry) != (root && name.Equals("LOD", StringComparison.OrdinalIgnoreCase)))
                throw new IOException("Unexpected output entry: " + entry);
        }
    }
    private static string FileHash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }
    private static bool Matches(string path, string hash) => File.Exists(path) && FileHash(path) == hash;
    private static string PixelHash(Bitmap bitmap)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var data = bitmap.LockBits(new Rectangle(0, 0, bitmap.Width, bitmap.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            var row = new byte[bitmap.Width * 4];
            for (int y = 0; y < bitmap.Height; y++)
            {
                Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), row, 0, row.Length);
                hash.AppendData(row);
            }
            return Convert.ToHexString(hash.GetHashAndReset());
        }
        finally { bitmap.UnlockBits(data); }
    }

    // Read alpha only; RGB values of fully transparent pixels are irrelevant.
    private static bool IsTransparent(Bitmap bitmap)
    {
        var data = bitmap.LockBits(new Rectangle(0, 0, bitmap.Width, bitmap.Height),
            ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            var row = new byte[bitmap.Width * 4];
            for (int y = 0; y < bitmap.Height; y++)
            {
                Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), row, 0, row.Length);
                for (int x = 3; x < row.Length; x += 4)
                    if (row[x] != 0) return false;
            }
            return true;
        }
        finally { bitmap.UnlockBits(data); }
    }

    public static int Run(string[] args)
    {
        if ((args.Length != 8 && !(args.Length == 9 && args[8] == "--incremental")) || !int.TryParse(args[3], out int x) ||
            !int.TryParse(args[4], out int y) || !int.TryParse(args[5], out int w) ||
            !int.TryParse(args[6], out int h) || !int.TryParse(args[7], out int ppu))
        {
            Console.Error.WriteLine("Usage: GameTool --compile-landscape <image> <output> <x> <y> <width> <height> <ppu> [--incremental]");
            return 2;
        }
        try
        {
            var region = new LandscapeRegion { X=x, Y=y, Width=w, Height=h, PixelsPerUnit=ppu };
            region.Validate();
            using var source = new Bitmap(args[1]);
            int count = Compile(source, region, args[2], args.Length == 9);
            Console.WriteLine($"Compiled {count} full + {count} LOD chunks; skipped {region.Count - count} empty: {Path.GetFullPath(args[2])}");
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex.Message); return 1; }
    }
}
