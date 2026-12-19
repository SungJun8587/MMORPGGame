using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Core.Graphics.Chunked;
using Game.MapCore;

namespace GameViewer.App.Render
{
    // One immutable authored region. All sources below return top-down premultiplied RGBA8,
    // as required by the existing GPU ground pass (ONE, ONE_MINUS_SRC_ALPHA).
    // The catalog owns CIMG handles; dispose it only after the streaming session is stopped.
    internal sealed class LandscapeChunkCatalog : IDisposable
    {
        private const int FullChunkSize = 1024;
        private readonly HashSet<int> empty;
        private readonly CimgLodSet files;
        internal LodChunkSource Source { get; }
        internal int X { get; }
        internal int Y { get; }
        internal int PixelsPerUnit { get; }

        private LandscapeChunkCatalog(LandscapeRegion region, LodChunkSource source, CimgLodSet files)
        {
            X = region.X; Y = region.Y; PixelsPerUnit = region.PixelsPerUnit;
            empty = new HashSet<int>(region.EmptyChunks);
            if (source.Width != region.Width * PixelsPerUnit ||
                source.Height != region.Height * PixelsPerUnit ||
                source.ChunkSize != FullChunkSize ||
                source.Columns != region.Columns || source.Rows != region.Rows)
                throw new InvalidDataException("LOD geometry does not match Landscape.json.");
            Source = source;
            this.files = files;
        }

        internal static LandscapeChunkCatalog OpenPng(string directory, int levelCount = 3,
            Action<Bitmap, int> applyAuthoredBlend = null)
        {
            // Explicit manifest, not LandscapeRegion.Load's legacy default.
            directory = Path.GetFullPath(directory);
            var region = ReadRegion(directory);
            if (levelCount < 1 || levelCount > 11)
                throw new ArgumentOutOfRangeException(nameof(levelCount));
            var levels = new IChunkSource[levelCount];
            for (int i = 0; i < levels.Length; ++i)
                levels[i] = new PngLevel(directory, region, i, applyAuthoredBlend);
            return new LandscapeChunkCatalog(region, new LodChunkSource(levels), null);
        }

        // Paths ordered LOD0..LOD(n-1); alpha convention must be stated by the asset producer.
        // CIMG does not encode alpha convention. Premultiply straight data before GPU upload.
        internal static LandscapeChunkCatalog OpenCimg(string directory,
            IReadOnlyList<string> orderedPaths, bool pixelsArePremultiplied)
        {
            directory = Path.GetFullPath(directory);
            var region = ReadRegion(directory);
            ArgumentNullException.ThrowIfNull(orderedPaths);
            if (orderedPaths.Count < 1 || orderedPaths.Count > 16)
                throw new ArgumentOutOfRangeException(nameof(orderedPaths));
            var paths = new string[orderedPaths.Count];
            for (int i = 0; i < paths.Length; i++)
                paths[i] = Path.GetFullPath(orderedPaths[i], directory);
            var set = new CimgLodSet(paths);
            try
            {
                var levels = new IChunkSource[set.Source.LevelCount];
                for (int i = 0; i < levels.Length; ++i)
                {
                    var raw = set.Source.GetSource(i);
                    levels[i] = pixelsArePremultiplied ? raw : new PremultiplyLevel(raw);
                }
                return new LandscapeChunkCatalog(region, new LodChunkSource(levels), set);
            }
            catch { set.Dispose(); throw; }
        }

        private static LandscapeRegion ReadRegion(string directory)
        {
            if (!File.Exists(Path.Combine(directory, "Landscape.json")))
                throw new FileNotFoundException("Landscape.json missing.", directory);
            return LandscapeRegion.Load(directory);
        }

        internal bool IsEmpty(ChunkKey key)
        {
            Source.GetWorldBounds(key); // validates coordinates
            return empty.Contains(key.Y * Source.Columns + key.X);
        }

        internal RectangleF WorldBounds(ChunkKey key)
        {
            var b = Source.GetWorldBounds(key);
            return new RectangleF(X + b.X / (float)PixelsPerUnit,
                Y + b.Y / (float)PixelsPerUnit,
                b.Width / (float)PixelsPerUnit, b.Height / (float)PixelsPerUnit);
        }

        public void Dispose() => files?.Dispose();

        private sealed class PngLevel : IChunkSource
        {
            private readonly string directory;
            private readonly int columns, rows, fullWidth, fullHeight, factor;
            private readonly HashSet<int> empty;
            private readonly Action<Bitmap, int> blend;
            public int Width => Ceil(fullWidth, factor);
            public int Height => Ceil(fullHeight, factor);
            public int ChunkSize => FullChunkSize / factor;
            public int Columns => columns;
            public int Rows => rows;

            internal PngLevel(string directory, LandscapeRegion region, int level,
                Action<Bitmap, int> blend)
            {
                this.directory = directory;
                fullWidth = region.Width * region.PixelsPerUnit;
                fullHeight = region.Height * region.PixelsPerUnit;
                columns = region.Columns; rows = region.Rows;
                factor = 1 << level;
                empty = new HashSet<int>(region.EmptyChunks);
                this.blend = blend;
            }

            private static int Ceil(int n, int d) => 1 + (n - 1) / d;

            // Synchronous GDI decode is executed by ChunkLoader's background workers.
            // Never call this directly on the GL/render thread.
            public ValueTask<ChunkBuffer> ReadChunkAsync(ChunkKey key, CancellationToken ct)
            {
                if ((uint)key.X >= (uint)Columns || (uint)key.Y >= (uint)Rows)
                    throw new ArgumentOutOfRangeException(nameof(key));
                ct.ThrowIfCancellationRequested();
                int index = key.Y * Columns + key.X;
                int fullW = Math.Min(FullChunkSize, fullWidth - key.X * FullChunkSize);
                int fullH = Math.Min(FullChunkSize, fullHeight - key.Y * FullChunkSize);
                int w = Ceil(fullW, factor), h = Ceil(fullH, factor);
                if (empty.Contains(index))
                {
                    var transparent = ChunkBuffer.Rent(w, h);
                    transparent.Memory.Span.Clear();
                    return ValueTask.FromResult(transparent);
                }

                string name = $"{key.Y:D3}_{key.X:D3}.png";
                string full = Path.Combine(directory, name);
                // Existing LOD preview may have a different reduction factor.
                // Only an exactly matching preview can be used; otherwise derive from full PNG.
                if (factor > 1)
                {
                    string preview = Path.Combine(directory, "LOD", name);
                    if (File.Exists(preview))
                    {
                        Bitmap image = null;
                        try { image = new Bitmap(preview); }
                        catch (Exception ex) when (ex is ArgumentException ||
                            ex is IOException || ex is ExternalException)
                        {
                            // Bad optional preview does not suppress a valid full image.
                        }
                        if (image != null)
                        {
                            using (image)
                            {
                                if (image.Width == w && image.Height == h)
                                    return ValueTask.FromResult(Convert(image, w, h, index, ct));
                            }
                        }
                    }
                }
                ct.ThrowIfCancellationRequested();
                if (!File.Exists(full))
                    throw new FileNotFoundException("Landscape chunk missing.", full);
                using var source = new Bitmap(full);
                if (source.Width != fullW || source.Height != fullH)
                    throw new InvalidDataException("Landscape chunk dimensions: " + full);
                return ValueTask.FromResult(Convert(source, w, h, index, ct));
            }

            private ChunkBuffer Convert(Bitmap image, int w, int h, int index, CancellationToken ct)
            {
                ct.ThrowIfCancellationRequested();
                using var bitmap = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
                using (var g = Graphics.FromImage(bitmap))
                {
                    g.CompositingMode = CompositingMode.SourceCopy;
                    if (image.Width == w && image.Height == h)
                        g.DrawImageUnscaled(image, 0, 0);
                    else
                    {
                        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                        using var attributes = new ImageAttributes();
                        attributes.SetWrapMode(WrapMode.TileFlipXY);
                        g.DrawImage(image, new Rectangle(0, 0, w, h), 0, 0,
                            image.Width, image.Height, GraphicsUnit.Pixel, attributes);
                    }
                }
                ct.ThrowIfCancellationRequested();
                blend?.Invoke(bitmap, index); // optional worker-safe legacy feather operation
                ct.ThrowIfCancellationRequested();
                var buffer = ChunkBuffer.Rent(w, h);
                try
                {
                    var row = new byte[checked(w * 4)];
                    var data = bitmap.LockBits(new Rectangle(0, 0, w, h),
                        ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
                    try
                    {
                        for (int y = 0; y < h; y++)
                        {
                            ct.ThrowIfCancellationRequested();
                            Marshal.Copy(IntPtr.Add(data.Scan0, checked(y * data.Stride)), row, 0, row.Length);
                            var dest = buffer.Memory.Span.Slice(y * row.Length, row.Length);
                            for (int p = 0; p < row.Length; p += 4)
                            {
                                dest[p] = row[p + 2]; dest[p + 1] = row[p + 1];
                                dest[p + 2] = row[p]; dest[p + 3] = row[p + 3];
                            }
                        }
                    }
                    finally { bitmap.UnlockBits(data); }
                    ct.ThrowIfCancellationRequested();
                    return buffer;
                }
                catch { buffer.Release(); throw; }
            }
        }

        private sealed class PremultiplyLevel : IChunkSource
        {
            private readonly IChunkSource inner;
            internal PremultiplyLevel(IChunkSource inner) => this.inner = inner;
            public int Width => inner.Width;
            public int Height => inner.Height;
            public int ChunkSize => inner.ChunkSize;
            public int Columns => inner.Columns;
            public int Rows => inner.Rows;
            // CIMG produces an exclusive owned buffer. Do not modify a borrowed cache buffer.
            public async ValueTask<ChunkBuffer> ReadChunkAsync(ChunkKey key, CancellationToken ct)
            {
                var buffer = await inner.ReadChunkAsync(key, ct).ConfigureAwait(false);
                try { Premultiply(buffer, ct); return buffer; }
                catch { buffer.Release(); throw; }
            }

            private static void Premultiply(ChunkBuffer buffer, CancellationToken ct)
            {
                var pixels = buffer.Memory.Span;
                for (int i = 0; i < pixels.Length; i += 4)
                {
                    if ((i & 65535) == 0) ct.ThrowIfCancellationRequested();
                    int a = pixels[i + 3];
                    for (int j = 0; j < 3; j++)
                        pixels[i + j] = (byte)((pixels[i + j] * a + 127) / 255);
                }
                ct.ThrowIfCancellationRequested();
            }
        }
    }
}
