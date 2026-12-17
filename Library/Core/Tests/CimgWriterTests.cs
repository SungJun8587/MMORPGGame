using Core.Graphics.Chunked;
using System.IO.Compression;
using Xunit;

namespace Core.Tests;

[Collection("Chunked memory isolation")]
public sealed class CimgWriterTests
{
    private static void Fill(int x, int y, int w, int h, Span<byte> dest)
        => dest.Fill((byte)(x + y + 42));

    private static void InDirectory(Action<string> action)
    {
        string dir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try { action(dir); }
        finally { Directory.Delete(dir, true); }
    }

    [Theory]
    [InlineData(1, ChunkCodec.Raw)]
    [InlineData(1, ChunkCodec.Deflate)]
    [InlineData(2, ChunkCodec.Raw)]
    [InlineData(2, ChunkCodec.Deflate)]
    public async Task RoundTrip(int version, ChunkCodec codec)
    {
        string path = Path.GetTempFileName();
        try
        {
            var progress = new List<CimgWriteProgress>();
            ChunkedImageFormat.Write(path, 3, 3, 2, Fill, new CimgWriterOptions
            {
                Version = version, Codec = codec, CompressionLevel = CompressionLevel.Optimal,
                Progress = progress.Add
            });
            Assert.Equal(new[] {1,2,3,4}, progress.Select(p => p.CompletedChunks).ToArray());
            Assert.All(progress, p => Assert.Equal(4, p.TotalChunks));
            using var reader = new ChunkedImageFile(path);
            Assert.Equal(new CimgFileInfo(version,3,3,2,2,2,codec,version == 2), reader.Info);
            var buf = await reader.ReadChunkAsync(new ChunkKey(1,1), default);
            try { Assert.Equal(new byte[] {46,46,46,46}, buf.Memory.ToArray()); }
            finally { buf.Release(); }
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void LegacyDefaultsRemainV1() => InDirectory(dir =>
    {
        string path = Path.Combine(dir, "old.cimg");
        ChunkedImageFormat.Write(path, 2, 2, 2, Fill);
        using var reader = new ChunkedImageFile(path);
        Assert.Equal(1, reader.Version);
        Assert.False(reader.HasChecksums);
    });

    [Fact]
    public void CancellationPreservesTarget() => InDirectory(dir =>
    {
        string path = Path.Combine(dir, "old.cimg");
        byte[] original = {1,2,3};
        File.WriteAllBytes(path, original);
        using var cts = new CancellationTokenSource();
        Assert.ThrowsAny<OperationCanceledException>(() =>
            ChunkedImageFormat.Write(path, 4, 4, 2, Fill,
                new CimgWriterOptions { Progress = _ => cts.Cancel() }, cts.Token));
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.Single(Directory.GetFiles(dir));
    });

    [Fact]
    public void ProviderFailurePreservesTarget() => InDirectory(dir =>
    {
        string path = Path.Combine(dir, "old.cimg");
        File.WriteAllText(path, "original");
        Assert.Throws<InvalidOperationException>(() =>
            ChunkedImageFormat.Write(path, 4, 4, 2,
                (x,y,w,h,d) => throw new InvalidOperationException(), new CimgWriterOptions()));
        Assert.Equal("original", File.ReadAllText(path));
        Assert.Single(Directory.GetFiles(dir));
    });

    [Fact]
    public void NoOverwritePreservesTarget() => InDirectory(dir =>
    {
        string path = Path.Combine(dir, "old.cimg");
        File.WriteAllText(path, "original");
        Assert.ThrowsAny<IOException>(() => ChunkedImageFormat.Write(path, 2, 2, 2, Fill,
            new CimgWriterOptions { Overwrite = false }));
        Assert.Equal("original", File.ReadAllText(path));
        Assert.Single(Directory.GetFiles(dir));
    });

    [Fact]
    public void UnsupportedVersionRejected() => InDirectory(dir =>
    {
        Assert.False(ChunkedImageFormat.IsSupportedVersion(3));
        Assert.Throws<ArgumentException>(() => ChunkedImageFormat.Write(
            Path.Combine(dir,"bad.cimg"), 2,2,2,Fill,new CimgWriterOptions { Version = 3 }));
        Assert.Empty(Directory.GetFiles(dir));
    });
}
