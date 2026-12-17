using System.Buffers.Binary;
using System.IO.Compression;
using Core.Graphics.Chunked;
using Xunit;

namespace Core.Tests;

[Collection("Chunked memory isolation")]
public sealed class CimgReadTests
{
    [Theory]
    [InlineData(15)]
    [InlineData(17)]
    public async Task RejectWrongDecodedSize(int size)
    {
        using var compressed = new MemoryStream();
        using (var ds = new DeflateStream(compressed, CompressionLevel.Fastest, true))
            ds.Write(new byte[size]);
        byte[] payload = compressed.ToArray();
        byte[] file = new byte[36 + payload.Length];
        int[] header = { 0x474D4943, 1, 2, 2, 2, 1 };
        for (int i = 0; i < header.Length; i++)
            BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(i * 4), header[i]);
        BinaryPrimitives.WriteInt64LittleEndian(file.AsSpan(24), 36);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(32), payload.Length);
        payload.CopyTo(file, 36);
        string path = Path.GetTempFileName();
        var before = ChunkMemoryTracker.GetSnapshot();
        try
        {
            File.WriteAllBytes(path, file);
            using var reader = new ChunkedImageFile(path);
            await Assert.ThrowsAsync<InvalidDataException>(async () =>
            {
                var buffer = await reader.ReadChunkAsync(new ChunkKey(0, 0), default);
                buffer.Release();
            });
        }
        finally { File.Delete(path); }
        Assert.Equal(before.ActiveBuffers, ChunkMemoryTracker.GetSnapshot().ActiveBuffers);
        Assert.Equal(before.ActiveReferences, ChunkMemoryTracker.GetSnapshot().ActiveReferences);
    }

    [Theory]
    [InlineData(ChunkCodec.Raw)]
    [InlineData(ChunkCodec.Deflate)]
    public async Task ConcurrentReadsAndDisposal(ChunkCodec codec)
    {
        string path = Path.GetTempFileName();
        var before = ChunkMemoryTracker.GetSnapshot();
        try
        {
            ChunkedImageFormat.Write(path, 129, 65, 64,
                (x, y, w, h, dest) => dest.Fill((byte)(x + y)), codec);
            using var reader = new ChunkedImageFile(path);
            using var cancel = new CancellationTokenSource();
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            {
                var b = await reader.ReadChunkAsync(new ChunkKey(0, 0), cancel.Token);
                b.Release();
            });
            var tasks = Enumerable.Range(0, 48).Select(async i =>
            {
                int x = i % 3, y = (i / 3) % 2;
                var b = await reader.ReadChunkAsync(new ChunkKey(x, y), default);
                try
                {
                    Assert.Equal(x == 2 ? 1 : 64, b.Width);
                    Assert.Equal(y == 1 ? 1 : 64, b.Height);
                    Assert.All(b.Memory.ToArray(), v => Assert.Equal((byte)((x+y)*64), v));
                }
                finally { b.Release(); }
            }).ToArray();
            reader.Dispose();
            await Task.WhenAll(tasks);
            await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
            {
                var b = await reader.ReadChunkAsync(new ChunkKey(0, 0), default);
                b.Release();
            });
        }
        finally { File.Delete(path); }
        Assert.Equal(before.ActiveBuffers, ChunkMemoryTracker.GetSnapshot().ActiveBuffers);
        Assert.Equal(before.ActiveReferences, ChunkMemoryTracker.GetSnapshot().ActiveReferences);
    }
}
