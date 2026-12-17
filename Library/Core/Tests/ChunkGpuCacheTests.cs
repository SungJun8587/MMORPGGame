using System;
using System.Collections.Generic;
using Core.Graphics.Chunked;
using Core.Gfx.ChunkTextures;
using Xunit;

namespace Core.Tests;

[Collection("Chunked memory isolation")]
public sealed class ChunkGpuCacheTests
{
    private sealed class Device : IChunkTextureDevice
    {
        private uint _next;
        public int Uploads;
        public readonly HashSet<uint> Live = new();
        public void VerifyAccess() { }
        public uint Create(int w, int h) { Live.Add(++_next); return _next; }
        public void Upload(uint id, int w, int h, ReadOnlyMemory<byte> rgba)
        { Assert.Contains(id, Live); Uploads++; }
        public void Delete(uint id) => Assert.True(Live.Remove(id));
    }

    private static void Add(ChunkCache cpu, ChunkKey key)
    {
        var b = ChunkBuffer.Rent(2, 2);
        b.Memory.Span.Fill(42);
        Assert.True(cpu.TryAddOwned(key, b));
    }

    [Fact]
    public void CpuHitUploadsOnceAndGpuHitSurvivesCpuEviction()
    {
        var d = new Device();
        using var cpu = new ChunkCache(4096);
        using var pool = new ChunkTexturePool(d, 4, 32);
        using var gpu = new ChunkGpuCache(pool, cpu);
        var a = new ChunkKey(0, 0);
        var b = new ChunkKey(1, 0);
        Add(cpu, a);
        gpu.BeginFrame(new[] { a });
        try
        {
            Assert.False(gpu.TryGetOrUpload(b, out _));
            Assert.True(gpu.TryGetOrUpload(a, out var id));
            cpu.Remove(a);
            Assert.True(gpu.TryGetOrUpload(a, out var again));
            Assert.Equal(id, again);
            Assert.Equal(1, d.Uploads);
        }
        finally { gpu.EndFrame(); }
    }

    [Fact]
    public void VisibleAndSubmittedProtectedThenOldestEvicted()
    {
        var d = new Device();
        using var cpu = new ChunkCache(4096);
        using var pool = new ChunkTexturePool(d, 4, 32);
        using var gpu = new ChunkGpuCache(pool, cpu);
        var a = new ChunkKey(0, 0);
        var b = new ChunkKey(1, 0);
        var c = new ChunkKey(2, 0);
        Add(cpu, a); Add(cpu, b); Add(cpu, c);
        gpu.BeginFrame(new[] { a });
        try
        {
            Assert.True(gpu.TryGetOrUpload(a, out _));
            Assert.True(gpu.TryGetOrUpload(b, out _));
            Assert.False(gpu.TryGetOrUpload(c, out _));
            Assert.Equal(2, gpu.Count);
        }
        finally { gpu.EndFrame(); }
        gpu.BeginFrame(new[] { a, c });
        try
        {
            Assert.True(gpu.TryGetOrUpload(c, out _));
            Assert.True(gpu.TryGetOrUpload(a, out _));
            Assert.False(gpu.TryGetOrUpload(b, out _));
            Assert.Equal(3, d.Uploads);
            Assert.Equal(32L, pool.GetMemorySnapshot().TotalBytes);
        }
        finally { gpu.EndFrame(); }
        Assert.True(gpu.Invalidate(a));
        Assert.Equal(1, gpu.Count);
    }
}
