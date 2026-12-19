using System;
using Core.Net;
using Xunit;

namespace Core.Tests;

public class NetworkBufferLifetimeTests
{
    [Fact]
    public void LargeReceiveBufferIsReturnedOnlyWhenEmpty()
    {
        var buffer = new RecvBuffer(128 * 1024);
        buffer.EnsureRented();
        byte[] original = buffer.Array;
        original[0] = 42;
        Assert.True(buffer.OnWrite(1));
        buffer.ReleaseIfEmpty();
        Assert.Same(original, buffer.Array);
        Assert.Equal((byte)42, buffer.ReadSpan[0]);
        Assert.True(buffer.OnRead(1));
        buffer.ReleaseIfEmpty();
        Assert.Null(buffer.Array);
        Assert.Equal(0, buffer.DataSize);
        buffer.Release();
        buffer.EnsureRented();
        Assert.Equal(buffer.Capacity, buffer.FreeSize);
        buffer.Release();
    }

    [Fact]
    public void SharedSendBufferSurvivesChunkRotation()
    {
        byte[] expected = { 1, 2, 3, 4 };
        SendBuffer first = SendBufferManager.Create(expected);
        for (int i = 0; i < 8; i++)
        {
            SendBuffer next = SendBufferManager.Open(64 * 1024);
            next.Buffer.Fill((byte)i);
            next.Close(next.AllocSize);
        }
        Assert.Equal(expected, first.Data.ToArray());
    }
}
