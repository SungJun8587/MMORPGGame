using System;
using System.Collections.Generic;
using Core.Gfx.ChunkTextures;
using Xunit;

namespace Core.Tests;

public sealed class ChunkTextureBudgetTests
{
    private sealed class Device : IChunkTextureDevice
    {
        public uint Next;
        public bool FailUpload, FailDelete;
        public readonly HashSet<uint> Live = new();
        public void VerifyAccess() { }
        public uint Create(int w, int h) { Live.Add(++Next); return Next; }
        public void Upload(uint id, int w, int h, ReadOnlyMemory<byte> rgba)
        { if (FailUpload) throw new InvalidOperationException(); }
        public void Delete(uint id)
        { if (FailDelete) throw new InvalidOperationException(); Assert.True(Live.Remove(id)); }
    }
    [Fact]
    public void BudgetIncludesActiveAndIdleAndRejectsWithoutEviction()
    {
        var d = new Device();
        using var p = new ChunkTexturePool(d, 16, 32);
        using var a = p.Rent(2, 2, new byte[16]);
        using (p.Rent(1, 2, new byte[8])) { }
        Assert.Throws<InvalidOperationException>(() => p.Rent(3, 2, new byte[24]));
        Assert.Equal(24L, p.GetMemorySnapshot().TotalBytes);
        using var b = p.Rent(2, 2, new byte[16]);
        var s = p.GetMemorySnapshot();
        Assert.Equal(32L, s.ActiveBytes);
        Assert.Equal(0L, s.IdleBytes);
        Assert.Equal(32L, s.PeakBytes);
        Assert.Equal(1L, s.IdleEvictions);
        Assert.False(p.TrySetBudget(16));
        Assert.Equal(32L, p.GetMemorySnapshot().BudgetBytes);
    }
    [Fact]
    public void OldestIdleEvictedAndReusePreservesBytes()
    {
        var d = new Device();
        using var p = new ChunkTexturePool(d, 16, 64);
        uint first, second;
        using (var a = p.Rent(1, 1, new byte[4])) first = a.TextureId;
        using (var b = p.Rent(1, 2, new byte[8])) second = b.TextureId;
        using (var a = p.Rent(1, 1, new byte[4])) Assert.Equal(first, a.TextureId);
        Assert.True(p.TrySetBudget(4));
        Assert.DoesNotContain(second, d.Live);
        Assert.Contains(first, d.Live);
        Assert.Equal(1L, p.GetMemorySnapshot().Reused);
        p.Dispose();
        Assert.Equal(0L, p.GetMemorySnapshot().TotalBytes);
    }
    [Fact]
    public void FailedCleanupIsAccountedAndRetriedOnDispose()
    {
        var d = new Device();
        using var p = new ChunkTexturePool(d, 16, 4);
        d.FailUpload = d.FailDelete = true;
        Assert.Throws<InvalidOperationException>(() => p.Rent(1, 1, new byte[4]));
        Assert.Equal(4L, p.GetMemorySnapshot().QuarantineBytes);
        Assert.Throws<InvalidOperationException>(() => p.Rent(1, 1, new byte[4]));
        d.FailDelete = false;
        p.Dispose();
        Assert.Empty(d.Live);
        Assert.Equal(0L, p.GetMemorySnapshot().TotalBytes);
    }
}
