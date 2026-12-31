using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Core.Util;
using Xunit;

namespace Core.Tests;

public sealed class GS03IPoolTests
{
    private sealed class Marker { }

    [Fact]
    public void LeaseDisposeIsIdempotent()
    {
        var pool = new ObjectPool<Marker>(() => new Marker(), 2);
        var lease = pool.Lease();
        Marker value = lease.Value;
        Parallel.For(0, 64, _ => lease.Dispose());
        Assert.Throws<ObjectDisposedException>(() => { _ = lease.Value; });
        Marker first = pool.Rent();
        Marker second = pool.Rent();
        Assert.Same(value, first);
        Assert.NotSame(first, second);
    }

    [Fact]
    public void RawListIsClearedEvenAfterExceptionalWork()
    {
        List<Marker> list = ListPool<Marker>.Rent();
        Action work = () =>
        {
            try { list.Add(new Marker()); throw new InvalidOperationException(); }
            finally { ListPool<Marker>.Return(list); }
        };
        Assert.Throws<InvalidOperationException>(work);
        var next = ListPool<Marker>.Rent();
        try { Assert.Empty(next); Assert.Same(list, next); }
        finally { ListPool<Marker>.Return(next); }
    }

    [Fact]
    public void OversizedListIsNotRetained()
    {
        var list = new List<Marker>(ListPool<Marker>.MaxRetainedCapacity + 1);
        ListPool<Marker>.Return(list);
        var next = ListPool<Marker>.Rent();
        try { Assert.NotSame(list, next); Assert.Empty(next); }
        finally { ListPool<Marker>.Return(next); }
    }
}
