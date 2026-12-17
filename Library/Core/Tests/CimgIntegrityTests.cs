using System.Buffers.Binary;
using Core.Graphics.Chunked;
using Xunit;

namespace Core.Tests;

[Collection("Chunked memory isolation")]
public sealed class CimgIntegrityTests
{
    [Fact]
    public void StandardCrcVector()
    {
        Assert.Equal(0xCBF43926u, CimgCrc32.Compute("123456789"u8));
        Assert.Equal(0u, CimgCrc32.Compute(Array.Empty<byte>()));
    }

    [Theory]
    [InlineData(ChunkCodec.Raw, false)]
    [InlineData(ChunkCodec.Deflate, false)]
    [InlineData(ChunkCodec.Raw, true)]
    [InlineData(ChunkCodec.Deflate, true)]
    public async Task RoundTrip(ChunkCodec codec, bool checksums)
    {
        string path = Path.GetTempFileName();
        try
        {
            ChunkedImageFormat.Write(path, 3, 2, 2,
                (x,y,w,h,dest) => dest.Fill((byte)(42+x)), codec, checksums);
            using var reader = new ChunkedImageFile(path);
            Assert.Equal(checksums ? 2 : 1, reader.Version);
            Assert.Equal(checksums, reader.HasChecksums);
            var b = await reader.ReadChunkAsync(new ChunkKey(1,0), default);
            try { Assert.All(b.Memory.ToArray(), v => Assert.Equal((byte)44,v)); }
            finally { b.Release(); }
            Assert.Equal(0, reader.CorruptChunkCount);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(ChunkCodec.Raw)]
    [InlineData(ChunkCodec.Deflate)]
    public async Task CorruptionIsIsolated(ChunkCodec codec)
    {
        string path = Path.GetTempFileName();
        var before = ChunkMemoryTracker.GetSnapshot();
        try
        {
            ChunkedImageFormat.Write(path, 4, 2, 2,
                (x,y,w,h,dest) => dest.Fill((byte)(42+x)), codec, true);
            byte[] file = File.ReadAllBytes(path);
            if (codec == ChunkCodec.Raw)
            {
                int offset = checked((int)BinaryPrimitives.ReadInt64LittleEndian(file.AsSpan(24)));
                file[offset] ^= 1;
            }
            else file[36] ^= 1; // corrupt stored CRC, not compressed bytes
            File.WriteAllBytes(path,file);
            using var reader = new ChunkedImageFile(path);
            var bad = new ChunkKey(0,0);
            for (int i=0;i<3;i++)
                await Assert.ThrowsAsync<InvalidDataException>(async () =>
                {
                    var b = await reader.ReadChunkAsync(bad, default);
                    b.Release();
                });
            Assert.True(reader.TryGetChunkError(bad,out var error));
            Assert.Contains("CRC32",error!);
            Assert.Equal(1,reader.CorruptChunkCount);
            var good = new ChunkKey(1,0);
            var valid = await reader.ReadChunkAsync(good,default);
            try { Assert.All(valid.Memory.ToArray(),v => Assert.Equal((byte)44,v)); }
            finally { valid.Release(); }
            Assert.False(reader.TryGetChunkError(good,out _));
        }
        finally { File.Delete(path); }
        var after = ChunkMemoryTracker.GetSnapshot();
        Assert.Equal(before.ActiveBuffers,after.ActiveBuffers);
        Assert.Equal(before.ActiveReferences,after.ActiveReferences);
    }
}
