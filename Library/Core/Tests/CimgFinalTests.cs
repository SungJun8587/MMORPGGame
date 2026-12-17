using Core.Graphics.Chunked;
using Xunit;

namespace Core.Tests;

[Collection("Chunked memory isolation")]
public sealed class CimgFinalTests
{
    [Theory]
    [InlineData(1, ChunkCodec.Raw)]
    [InlineData(1, ChunkCodec.Deflate)]
    [InlineData(2, ChunkCodec.Raw)]
    [InlineData(2, ChunkCodec.Deflate)]
    public async Task ConcurrentRoundTrip(int version, ChunkCodec codec)
    {
        string path = Path.GetTempFileName();
        var before = ChunkMemoryTracker.GetSnapshot();
        try
        {
            ChunkedImageFormat.Write(path, 2051, 1027, 256,
                (x,y,w,h,d) => d.Fill((byte)(x / 256 + y / 256 * 11)),
                new CimgWriterOptions { Version = version, Codec = codec });
            using var reader = new ChunkedImageFile(path);
            await Task.WhenAll(Enumerable.Range(0, 8).Select(worker => Task.Run(async () =>
            {
                for (int i = 0; i < 80; i++)
                {
                    int x = (i + worker) % reader.Columns;
                    int y = (i / reader.Columns + worker) % reader.Rows;
                    var b = await reader.ReadChunkAsync(new ChunkKey(x,y), default);
                    try
                    {
                        Assert.Equal(Math.Min(256,2051-x*256)*Math.Min(256,1027-y*256)*4, b.Memory.Length);
                        Assert.All(b.Memory.ToArray(), v => Assert.Equal((byte)(x+y*11), v));
                    }
                    finally { b.Release(); }
                }
            })));
            var m = reader.GetReadDiagnostics();
            Assert.Equal(640L, m.Completed);
            Assert.Equal(m.Completed, m.Succeeded);
            Assert.Equal(0L, m.Failed + m.Cancelled);
            Assert.Equal(0, m.Active);
            Assert.Equal(512, m.LatencySamples);
            Assert.Equal(m.BytesRead, m.SuccessfulPayloadBytes);
            Assert.True(m.DecodedBytes > 0);
            Assert.True(m.P95ReadMilliseconds <= m.MaxReadMilliseconds);
            if (codec == ChunkCodec.Raw)
            {
                Assert.Equal(m.DecodedBytes, m.BytesRead);
                Assert.Equal(0d, m.DecodeMilliseconds);
            }
            if (version == 1) Assert.Equal(0d, m.ChecksumMilliseconds);
            reader.Dispose();
            Assert.True(reader.GetReadDiagnostics().IsDisposed);
        }
        finally { File.Delete(path); }
        var after = ChunkMemoryTracker.GetSnapshot();
        Assert.Equal(before.ActiveBuffers, after.ActiveBuffers);
        Assert.Equal(before.ActiveReferences, after.ActiveReferences);
        Assert.Equal(before.ActiveRentedBytes, after.ActiveRentedBytes);
    }

    [Fact]
    public async Task CorruptionAndIsolationMetrics()
    {
        string path = Path.GetTempFileName();
        try
        {
            ChunkedImageFormat.Write(path, 2, 1, 1, (x,y,w,h,d) => d.Fill(42),
                new CimgWriterOptions { Codec = ChunkCodec.Raw });
            using (var f = new FileStream(path, FileMode.Open, FileAccess.Write))
            {
                f.Position = 24 + 2 * 16;
                f.WriteByte(99);
            }
            using var reader = new ChunkedImageFile(path);
            for (int i = 0; i < 2; i++)
                await Assert.ThrowsAsync<InvalidDataException>(async () =>
                { var b = await reader.ReadChunkAsync(new ChunkKey(0,0), default); b.Release(); });
            var good = await reader.ReadChunkAsync(new ChunkKey(1,0), default);
            good.Release();
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            { var b = await reader.ReadChunkAsync(new ChunkKey(1,0), cts.Token); b.Release(); });
            var m = reader.GetReadDiagnostics();
            Assert.Equal(3L, m.Completed);
            Assert.Equal(2L, m.Failed);
            Assert.Equal(1L, m.IsolatedRequests);
            Assert.Equal(1L, m.Succeeded);
            Assert.Equal(8L, m.BytesRead);
            Assert.Equal(4L, m.DecodedBytes);
            Assert.Equal(0L, m.Cancelled); // pre-admission cancellation is excluded
        }
        finally { File.Delete(path); }
    }
}
