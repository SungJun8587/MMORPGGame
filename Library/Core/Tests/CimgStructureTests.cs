using System.Buffers.Binary;
using Core.Graphics.Chunked;
using Xunit;

namespace Core.Tests;

[Collection("Chunked memory isolation")]
public sealed class CimgStructureTests
{
    private static byte[] Fixture()
    {
        // 3x2 image, 2x2 chunks: 16-byte and 8-byte raw payloads.
        var bytes = new byte[72];
        Put(bytes, 0, 0x474D4943);
        Put(bytes, 4, 1);
        Put(bytes, 8, 3);
        Put(bytes, 12, 2);
        Put(bytes, 16, 2);
        Put(bytes, 20, 0);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(24), 48);
        Put(bytes, 32, 16);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(36), 64);
        Put(bytes, 44, 8);
        Array.Fill(bytes, (byte)42, 48, 16);
        Array.Fill(bytes, (byte)99, 64, 8);
        return bytes;
    }

    private static void Put(byte[] bytes, int offset, int value) =>
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(offset), value);

    private static void Reject(byte[] bytes)
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, bytes);
            Assert.Throws<InvalidDataException>(() =>
            {
                using var reader = new ChunkedImageFile(path);
            });
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(4, 3)]
    [InlineData(8, 0)]
    [InlineData(12, -1)]
    [InlineData(16, 0)]
    [InlineData(16, 4097)]
    [InlineData(20, 99)]
    [InlineData(8, int.MaxValue)]
    public void RejectInvalidHeader(int offset, int value)
    {
        var bytes = Fixture();
        Put(bytes, offset, value);
        Reject(bytes);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(23)]
    [InlineData(47)]
    [InlineData(71)]
    public void RejectTruncation(int length) => Reject(Fixture()[..length]);

    [Theory]
    [InlineData(24, -1L)]
    [InlineData(24, 47L)]
    [InlineData(24, long.MaxValue)]
    [InlineData(36, 55L)]
    [InlineData(36, 48L)]
    public void RejectInvalidOffset(int position, long offset)
    {
        var bytes = Fixture();
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(position), offset);
        Reject(bytes);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(15)]
    [InlineData(17)]
    [InlineData(int.MaxValue)]
    public void RejectInvalidRawLength(int length)
    {
        var bytes = Fixture();
        Put(bytes, 32, length);
        Reject(bytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadValidEdgeChunk(bool reverse)
    {
        var bytes = Fixture();
        if (reverse)
        {
            BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(24), 56);
            BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(36), 48);
            Array.Fill(bytes, (byte)99, 48, 8);
            Array.Fill(bytes, (byte)42, 56, 16);
        }
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, bytes);
            using var reader = new ChunkedImageFile(path);
            Assert.Equal(2, reader.Columns);
            Assert.Equal(1, reader.Rows);
            var buffer = await reader.ReadChunkAsync(new ChunkKey(1, 0), CancellationToken.None);
            try
            {
                Assert.Equal(1, buffer.Width);
                Assert.Equal(2, buffer.Height);
                Assert.All(buffer.Memory.ToArray(), b => Assert.Equal((byte)99, b));
            }
            finally { buffer.Release(); }
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void RejectExcessiveCompressedPayload()
    {
        var bytes = Fixture();
        Array.Resize(ref bytes, 140000);
        Put(bytes, 20, 1);
        Put(bytes, 32, 100000);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(36), 120000);
        Reject(bytes);
    }
}
