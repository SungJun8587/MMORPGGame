using System;
using System.Collections.Generic;
using Core.Graphics.Chunked;
using Core.Gfx.ChunkTextures;
using Xunit;

namespace Core.Tests;

[Collection("Chunked memory isolation")]
public sealed class ChunkGpuRevisionTests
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
    public void ReplacementDeferredUntilFrameEnd()
    {
        var d = new Device();
        using var cpu = new ChunkCache(4096);
        using var pool = new ChunkTexturePool(d, 4, 32);
        using var gpu = new ChunkGpuCache(pool, cpu);
        var key = new ChunkKey(0, 0);
        Add(cpu, key);
        gpu.BeginFrame(new[] { key });
        Assert.True(gpu.TryGetOrUpload(key, out var id));
        Add(cpu, key);
        Assert.False(gpu.TryGetOrUpload(key, out _));
        Assert.Contains(id, d.Live);
        Assert.Equal(1, d.Uploads);
        gpu.EndFrame();
        gpu.BeginFrame(new[] { key });
        Assert.True(gpu.TryGetOrUpload(key, out _));
        Assert.Equal(2, d.Uploads);
        Assert.True(gpu.Invalidate(key));
        Assert.False(gpu.TryGetOrUpload(key, out _));
        gpu.EndFrame();
        Assert.Equal(0, gpu.Count);
    }

    [Fact]
    public void DestroyedContextAbandonDoesNotDeleteNames()
    {
        var d = new Device();
        using var cpu = new ChunkCache(4096);
        using var pool = new ChunkTexturePool(d);
        using var gpu = new ChunkGpuCache(pool, cpu);
        var key = new ChunkKey(0, 0);
        Add(cpu, key);
        gpu.BeginFrame(new[] { key });
        Assert.True(gpu.TryGetOrUpload(key, out var id));
        pool.AbandonDestroyedContext();
        gpu.AbandonDestroyedContext();
        Assert.Contains(id, d.Live); // no device delete; fake namespace not actually destroyed
        Assert.Throws<ObjectDisposedException>(() => pool.Rent(2, 2, new byte[16]));
        using var next = new ChunkTexturePool(new Device());
        Assert.NotEqual(pool.ContextGeneration, next.ContextGeneration);
    }

    [Fact]
    public void ClearBetweenFramesReturnsAllResidents()
    {
        var d = new Device();
        using var cpu = new ChunkCache(4096);
        using var pool = new ChunkTexturePool(d);
        using var gpu = new ChunkGpuCache(pool, cpu);
        var key = new ChunkKey(0, 0);
        Add(cpu, key);
        gpu.BeginFrame(new[] { key });
        Assert.True(gpu.TryGetOrUpload(key, out _));
        gpu.EndFrame();
        gpu.Clear();
        Assert.Equal(0, gpu.Count);
        Assert.Equal(0L, pool.GetMemorySnapshot().ActiveBytes);
    }
}
