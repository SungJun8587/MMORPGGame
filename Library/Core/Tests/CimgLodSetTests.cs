using Core.Graphics.Chunked;
using Xunit;

namespace Core.Tests;

[Collection("Chunked memory isolation")]
public sealed class CimgLodSetTests
{
    private static void Write(string path, int w, int h, int chunk, byte value)
        => ChunkedImageFormat.Write(path, w, h, chunk,
            (x, y, width, height, bytes) => bytes.Fill(value),
            new CimgWriterOptions { Codec = ChunkCodec.Raw, Version = 2 });

    [Fact]
    public async Task OpensAlignedFilesAndReadsPartialEdge()
    {
        string dir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string full = Path.Combine(dir, "full.cimg"), half = Path.Combine(dir, "half.cimg");
            Write(full, 7, 5, 4, 123);
            Write(half, 4, 3, 2, 45);
            using var set = new CimgLodSet(new[] { full, half });
            Assert.True(set.GetInfo(0).HasChecksums);
            Assert.Equal(2, set.Source.LevelCount);
            var key = new ChunkKey(1, 1);
            Assert.Equal(new LodChunkBounds(4, 4, 3, 1), set.Source.GetWorldBounds(key));
            var buffer = await set.Source.ReadChunkAsync(new LodChunkKey(key, 1));
            try
            {
                Assert.Equal(2, buffer.Width);
                Assert.Equal(1, buffer.Height);
                Assert.All(buffer.Memory.ToArray(), b => Assert.Equal((byte)45, b));
            }
            finally { buffer.Release(); }
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void RejectsDuplicateOrMisalignedLevelsAndClosesFiles()
    {
        string dir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string full = Path.Combine(dir, "full.cimg"), bad = Path.Combine(dir, "bad.cimg");
            Write(full, 7, 5, 4, 0);
            Write(bad, 3, 3, 2, 0);
            Assert.Throws<ArgumentException>(() => new CimgLodSet(new[] { full, full }));
            Assert.Throws<ArgumentException>(() => new CimgLodSet(new[] { full, bad }));
            using var exclusive = File.Open(full, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }
        finally { Directory.Delete(dir, true); }
    }
}
