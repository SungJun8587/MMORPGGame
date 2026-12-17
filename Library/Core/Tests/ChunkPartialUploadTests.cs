using System;
using System.Collections.Generic;
using Core.Graphics.Chunked;
using Core.Gfx.ChunkTextures;
using Xunit;
namespace Core.Tests;

[Collection("Chunked memory isolation")]
public sealed class ChunkPartialUploadTests
{
    private sealed class Device : IChunkTextureRowDevice
    {
        private uint next;
        public readonly HashSet<uint> Live = new();
        public readonly List<int> Offsets = new();
        public void VerifyAccess() { }
        public uint Create(int w, int h) { Live.Add(++next); return next; }
        public void Upload(uint id, int w, int h, ReadOnlyMemory<byte> rgba)
            => UploadRows(id, w, h, 0, h, rgba);
        public void UploadRows(uint id, int w, int h, int y, int rows, ReadOnlyMemory<byte> rgba)
        {
            Assert.Contains(id, Live);
            Assert.Equal(w * rows * 4, rgba.Length);
            Offsets.Add(y);
        }
        public void Delete(uint id) => Assert.True(Live.Remove(id));
    }
    [Fact]
    public void RowsRemainHiddenUntilComplete()
    {
        var d = new Device();
        using var pool = new ChunkTexturePool(d, 0, 64);
        using var cpu = new ChunkCache(4096);
        using var gpu = new ChunkGpuCache(pool, cpu);
        var key = new ChunkKey(0, 0);
        Assert.True(cpu.TryAddOwned(key, ChunkBuffer.Rent(4, 4)));
        var q = new ChunkUploadQueue(gpu);
        q.Enqueue(key);
        for (int i = 0; i < 4; i++)
        {
            gpu.BeginFrame(new[] { key });
            try
            {
                var r = q.Pump(new(16, 1, 10000));
                Assert.Equal(16L, r.ReservedBytes);
                Assert.Equal(i == 3, gpu.TryGetResident(key, out _));
                Assert.Equal(i == 3 ? 0 : 1, q.Count);
                Assert.Equal(64L, pool.GetMemorySnapshot().ActiveBytes);
                var progress = gpu.GetPartialProgress();
                if (i == 3) Assert.Null(progress);
                else Assert.Equal(i + 1, progress.Value.UploadedRows);
                var stats = q.GetDiagnostics();
                Assert.Equal(i + 1L, stats.Pumps);
                Assert.Equal((i + 1L) * 16, stats.ReservedBytes);
                Assert.Equal(i == 3 ? 1L : 0L, stats.Ready);
            }
            finally { gpu.EndFrame(); }
        }
        Assert.Equal(new[] { 0, 1, 2, 3 }, d.Offsets);
    }
    [Fact]
    public void GenerationCancelsUnfinishedTexture()
    {
        var d = new Device();
        using var pool = new ChunkTexturePool(d, 0, 64);
        using var cpu = new ChunkCache(4096);
        using var gpu = new ChunkGpuCache(pool, cpu);
        var key = new ChunkKey(0, 0);
        Assert.True(cpu.TryAddOwned(key, ChunkBuffer.Rent(4, 4)));
        var q = new ChunkUploadQueue(gpu);
        q.Enqueue(key);
        gpu.BeginFrame(new[] { key });
        try { q.Pump(new(16, 1, 10000)); }
        finally { gpu.EndFrame(); }
        q.RequestGeneration(new[] { key }, Array.Empty<ChunkKey>());
        Assert.Single(d.Live);
        q.RequestGeneration(new[] { new ChunkKey(1, 0) }, Array.Empty<ChunkKey>());
        Assert.Empty(d.Live);
        Assert.Null(gpu.GetPartialProgress());
        Assert.Equal(0L, pool.GetMemorySnapshot().ActiveBytes);
    }
}
