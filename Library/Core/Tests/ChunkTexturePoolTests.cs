using System;
using System.Collections.Generic;
using Core.Gfx.ChunkTextures;
using Xunit;

namespace Core.Tests;

public sealed class ChunkTexturePoolTests
{
    private sealed class Device : IChunkTextureDevice
    {
        public int Created, Uploaded, Deleted;
        public bool Fail;
        public readonly HashSet<uint> Live = new();
        public void VerifyAccess() { }
        public uint Create(int w, int h) { uint id = (uint)++Created; Live.Add(id); return id; }
        public void Upload(uint id, int w, int h, ReadOnlyMemory<byte> rgba)
        { Assert.Contains(id, Live); Uploaded++; if (Fail) throw new InvalidOperationException(); }
        public void Delete(uint id) { Assert.True(Live.Remove(id)); Deleted++; }
    }
    [Fact]
    public void ReusesExactSizeAndUploadsAgain()
    {
        var d = new Device();
        using var p = new ChunkTexturePool(d);
        uint id;
        using (var a = p.Rent(2, 2, new byte[16])) id = a.TextureId;
        using (var b = p.Rent(2, 2, new byte[16])) Assert.Equal(id, b.TextureId);
        using (var c = p.Rent(1, 4, new byte[16])) Assert.NotEqual(id, c.TextureId);
        Assert.Equal(2, d.Created);
        Assert.Equal(3, d.Uploaded);
    }
    [Fact]
    public void ExclusiveLeasesAndIdleLimit()
    {
        var d = new Device();
        using var p = new ChunkTexturePool(d, 1);
        var a = p.Rent(1, 1, new byte[4]);
        var b = p.Rent(1, 1, new byte[4]);
        Assert.NotEqual(a.TextureId, b.TextureId);
        Assert.Throws<InvalidOperationException>(p.Dispose);
        a.Dispose(); a.Dispose(); b.Dispose();
        Assert.Throws<ObjectDisposedException>(() => { _ = a.TextureId; });
        Assert.Equal(1, d.Deleted);
        p.Dispose();
        Assert.Empty(d.Live);
    }
    [Fact]
    public void UploadFailureDeletesTexture()
    {
        var d = new Device();
        using var p = new ChunkTexturePool(d);
        using (p.Rent(1, 1, new byte[4])) { }
        d.Fail = true;
        Assert.Throws<InvalidOperationException>(() => p.Rent(1, 1, new byte[4]));
        Assert.Empty(d.Live);
        Assert.Throws<ArgumentException>(() => p.Rent(1, 1, new byte[3]));
    }
}
