using System;
using System.Collections.Generic;
using Core.Graphics.Chunked;
using Core.Gfx.ChunkTextures;
using Xunit;

namespace Core.Tests;

[Collection("Chunked memory isolation")]
public sealed class ChunkGpuFinalTests
{
    private sealed class Device : IChunkTextureDevice
    {
        private uint next;
        public HashSet<uint> Live = new();
        public bool Fail;
        public void VerifyAccess() { }
        public uint Create(int w, int h) { Live.Add(++next); return next; }
        public void Upload(uint id, int w, int h, ReadOnlyMemory<byte> rgba)
        { Assert.Contains(id, Live); if (Fail) throw new InvalidOperationException("injected"); }
        public void Delete(uint id) => Assert.True(Live.Remove(id));
    }

    [Fact]
    public void RepeatedZonesReuseAndRelease()
    {
        var d = new Device();
        using (var pool = new ChunkTexturePool(d, 4, 64))
        {
            for (int zone = 0; zone < 100; zone++)
            {
                using var cpu = new ChunkCache(4096);
                using var gpu = new ChunkGpuCache(pool, cpu);
                for (int i = 0; i < 16; i++)
                {
                    var key = new ChunkKey(i, 0);
                    var b = ChunkBuffer.Rent(2, 2);
                    b.Memory.Span.Fill((byte)i);
                    Assert.True(cpu.TryAddOwned(key, b));
                    gpu.BeginFrame(new[] { key });
                    Assert.True(gpu.TryGetOrUpload(key, out var id));
                    Assert.True(gpu.TryGetOrUpload(key, out var same));
                    Assert.Equal(id, same);
                    Assert.True(pool.GetMemorySnapshot().TotalBytes <= 64);
                    gpu.EndFrame();
                }
                var s = gpu.GetDiagnostics();
                Assert.Equal(16L, s.Hits);
                Assert.Equal(16L, s.Uploads);
                Assert.Equal(12L, s.ResidentEvictions);
                gpu.Clear();
                Assert.Equal(0L, pool.GetMemorySnapshot().ActiveBytes);
            }
            var u = pool.GetUploadDiagnostics();
            Assert.Equal(1600L, u.Calls);
            Assert.Equal(25600L, u.UploadedBytes);
            Assert.Equal(4L, u.Created);
            Assert.Equal(1596L, u.Reused);
        }
        Assert.Empty(d.Live);
    }

    [Fact]
    public void FailedUploadIsCountedAndDeleted()
    {
        var d = new Device { Fail = true };
        using var pool = new ChunkTexturePool(d);
        Assert.Throws<InvalidOperationException>(() => pool.Rent(2, 2, new byte[16]));
        var s = pool.GetUploadDiagnostics();
        Assert.Equal(1L, s.Calls);
        Assert.Equal(1L, s.Failures);
        Assert.Equal(0L, s.UploadedBytes);
        Assert.Empty(d.Live);
        Assert.Equal(0L, pool.GetMemorySnapshot().TotalBytes);
    }
}
