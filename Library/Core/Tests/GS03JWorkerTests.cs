using Core.Util;
using Xunit;

namespace Core.Tests;

public class GS03JWorkerTests
{
    [Fact]
    public void TryPushRespectsCapacityAndProducerDone()
    {
        var queue = new BlockingTaskQueue<int>(1);
        Assert.True(queue.TryPush(1));
        Assert.False(queue.TryPush(2));
        Assert.True(queue.Pop(out int first, 0));
        Assert.Equal(1, first);
        Assert.True(queue.TryPush(2));
        queue.SetProducerDone();
        Assert.False(queue.TryPush(3));
        Assert.True(queue.Pop(out int second, 0));
        Assert.Equal(2, second);
        Assert.False(queue.Pop(out _, 0));
    }

    [Fact]
    public void ConcurrentTryPushNeverExceedsCapacity()
    {
        var queue = new BlockingTaskQueue<int>(32);
        int accepted = 0;
        Parallel.For(0, 1024, i =>
        {
            if (queue.TryPush(i)) Interlocked.Increment(ref accepted);
        });
        Assert.Equal(32, accepted);
        Assert.Equal(32, queue.Count);
        queue.Stop();
        Assert.False(queue.TryPush(0));
        Assert.Equal(0, queue.Count);
    }

    [Fact]
    public void TryPostRejectsFullQueueAndDrainsAcceptedWork()
    {
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var pool = new WorkerPool(1, maxQueueSize: 1);
        int executed = 0;
        try
        {
            Assert.True(pool.TryPost(() => { started.Set(); release.Wait(); }));
            Assert.True(started.Wait(TimeSpan.FromSeconds(5)));
            Assert.True(pool.TryPost(() => Interlocked.Increment(ref executed)));
            Assert.False(pool.TryPost(() => Interlocked.Add(ref executed, 100)));
        }
        finally { release.Set(); }
        Assert.True(pool.Stop(true, 5000));
        Assert.Equal(1, executed);
        Assert.False(pool.TryPost(() => { }));
    }
}
