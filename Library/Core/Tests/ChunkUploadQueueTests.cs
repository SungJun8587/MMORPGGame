using System;
using System.Collections.Generic;
using Core.Graphics.Chunked;
using Core.Gfx.ChunkTextures;
using Xunit;

namespace Core.Tests;

[Collection("Chunked memory isolation")]
public sealed class ChunkUploadQueueTests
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
    public void ByteAndCountLimitsAndRetry()
    {
        var d = new Device();
        using var pool = new ChunkTexturePool(d, 4, 64);
        using var cpu = new ChunkCache(4096);
        using var gpu = new ChunkGpuCache(pool, cpu);
        var q = new ChunkUploadQueue(gpu, 3);
        for (int i = 0; i < 3; i++)
        {
            var key = new ChunkKey(i, 0);
            Assert.True(cpu.TryAddOwned(key, ChunkBuffer.Rent(2, 2)));
            Assert.True(q.Enqueue(key));
            Assert.True(q.Enqueue(key));
        }
        Assert.False(q.Enqueue(new ChunkKey(4, 0)));
        gpu.BeginFrame(Array.Empty<ChunkKey>());
        try
        {
            var r = q.Pump(new ChunkUploadBudget(15, 3, 10000));
            Assert.Equal(0, r.Attempts);
            Assert.Equal(3, q.Count);
            Assert.False(gpu.TryGetResident(new ChunkKey(0, 0), out _));
            r = q.Pump(new ChunkUploadBudget(32, 1, 10000));
            Assert.Equal(1, r.Attempts);
            Assert.Equal(16L, r.ReservedBytes);
            Assert.Equal(2, q.Count);
        }
        finally { gpu.EndFrame(); }
        gpu.BeginFrame(Array.Empty<ChunkKey>());
        try
        {
            var r = q.Pump(new ChunkUploadBudget(32, 2, 10000));
            Assert.Equal(2, r.Attempts);
            Assert.Equal(0, q.Count);
            Assert.Equal(3L, pool.GetUploadDiagnostics().Calls);
        }
        finally { gpu.EndFrame(); }
    }

    [Fact]
    public void VisibleFirstAndGenerationReplacement()
    {
        var d = new Device();
        using var pool = new ChunkTexturePool(d, 4, 64);
        using var cpu = new ChunkCache(4096);
        using var gpu = new ChunkGpuCache(pool, cpu);
        var q = new ChunkUploadQueue(gpu, 3);
        var a = new ChunkKey(0, 0);
        var b = new ChunkKey(1, 0);
        var c = new ChunkKey(2, 0);
        Assert.True(cpu.TryAddOwned(b, ChunkBuffer.Rent(2, 2)));
        Assert.True(cpu.TryAddOwned(c, ChunkBuffer.Rent(2, 2)));
        Assert.Equal(1L, q.RequestGeneration(new[] { a, a }, new[] { a, b, c }));
        Assert.Equal(1, q.VisiblePending);
        Assert.Equal(2, q.PrefetchPending);
        gpu.BeginFrame(new[] { a });
        try
        {
            Assert.Equal(0, q.Pump(new(64, 4, 10000)).Attempts);
            Assert.Equal(3, q.Count);
        }
        finally { gpu.EndFrame(); }
        Assert.Equal(2L, q.RequestGeneration(new[] { b }, new[] { c, b }));
        Assert.Equal(2, q.Count);
        gpu.BeginFrame(new[] { b });
        try
        {
            Assert.Equal(1, q.Pump(new(16, 1, 10000)).Attempts);
            Assert.True(gpu.TryGetResident(b, out _));
            Assert.False(gpu.TryGetResident(c, out _));
            Assert.Equal(0, q.VisiblePending);
            Assert.Equal(1, q.PrefetchPending);
        }
        finally { gpu.EndFrame(); }
        Assert.True(q.Enqueue(c));
        Assert.Equal(1, q.VisiblePending);
        Assert.Equal(0, q.PrefetchPending);
        q.Clear();
        Assert.Equal(3L, q.Generation);
        Assert.Equal(0, q.Count);
    }

    [Fact]
    public void CapacityPrefersVisible()
    {
        var d = new Device();
        using var pool = new ChunkTexturePool(d, 4, 64);
        using var cpu = new ChunkCache(4096);
        using var gpu = new ChunkGpuCache(pool, cpu);
        var q = new ChunkUploadQueue(gpu, 2);
        var a = new ChunkKey(0, 0);
        var b = new ChunkKey(1, 0);
        var c = new ChunkKey(2, 0);
        q.RequestGeneration(new[] { a, a, b }, new[] { c });
        Assert.Equal(2, q.VisiblePending);
        Assert.Equal(0, q.PrefetchPending);
        Assert.False(q.Enqueue(c));
    }
}
