using Core.Net;
using Xunit;

namespace Core.Tests;

public sealed class SlowClientBackpressureTests
{
    [Fact]
    public void SlowQueueLimitLeavesCapacityForHealthyQueue()
    {
        var budget = new SendBudget(64);
        var slow = new SendQueue();
        var healthy = new SendQueue();
        slow.Init(16, budget);
        healthy.Init(16, budget);
        var packet = SendBufferManager.Create(new byte[8]);
        Assert.Equal(SendQueue.EnqueueResult.Queued, slow.Enqueue(packet, out bool start));
        Assert.True(start);
        Assert.Equal(SendQueue.EnqueueResult.Queued, slow.Enqueue(packet, out start));
        Assert.False(start);
        for (int i = 0; i < 100; i++)
        {
            Assert.Equal(SendQueue.EnqueueResult.Overflow, slow.Enqueue(packet, out start));
            Assert.False(start);
            Assert.Equal(SendQueue.EnqueueResult.Queued, healthy.Enqueue(packet, out start));
            Assert.True(start);
            var batch = new List<SendBuffer>();
            Assert.Equal(1, healthy.DequeueBatch(batch, 8, 64, out int bytes, out _));
            healthy.Complete(bytes);
            batch.Clear();
            Assert.Equal(0, healthy.DequeueBatch(batch, 8, 64, out _, out _));
            Assert.Equal(16L, budget.Pending);
        }
        Assert.Equal(0L, budget.Rejected);
        slow.Close(); healthy.Close();
        Assert.Equal(0L, budget.Pending);
    }

    [Fact]
    public void SharedBudgetExhaustionRecoversAfterSlowQueueCloses()
    {
        var budget = new SendBudget(24);
        var slow = new SendQueue(); var healthy = new SendQueue();
        slow.Init(0, budget); healthy.Init(0, budget);
        var packet = SendBufferManager.Create(new byte[8]);
        for (int i = 0; i < 3; i++)
            Assert.Equal(SendQueue.EnqueueResult.Queued, slow.Enqueue(packet, out _));
        var batch = new List<SendBuffer>();
        Assert.Equal(1, slow.DequeueBatch(batch, 1, 8, out int bytes, out _));
        Assert.Equal(SendQueue.EnqueueResult.Overflow, healthy.Enqueue(packet, out _));
        Assert.Equal(1L, budget.Rejected);
        slow.Close(); slow.Close();
        Assert.Equal(8L, slow.PendingBytes);
        Assert.Equal(8L, budget.Pending);
        Assert.Equal(SendQueue.EnqueueResult.Queued, healthy.Enqueue(packet, out _));
        slow.Complete(bytes);
        healthy.Close();
        Assert.Equal(0L, slow.PendingBytes);
        Assert.Equal(0L, budget.Pending);
    }

    [Fact]
    public void ConcurrentCloseAndInFlightCompletionReleaseExactlyOnce()
    {
        for (int round = 0; round < 100; round++)
        {
            var budget = new SendBudget(32);
            var queue = new SendQueue(); queue.Init(32, budget);
            var packet = SendBufferManager.Create(new byte[8]);
            for (int i = 0; i < 4; i++)
                Assert.Equal(SendQueue.EnqueueResult.Queued, queue.Enqueue(packet, out _));
            var batch = new List<SendBuffer>();
            Assert.Equal(2, queue.DequeueBatch(batch, 2, 16, out int bytes, out _));
            Parallel.Invoke(queue.Close, () => queue.Complete(bytes), queue.Close);
            Assert.Equal(0L, queue.PendingBytes);
            Assert.Equal(0L, budget.Pending);
            Assert.Equal(SendQueue.EnqueueResult.Rejected, queue.Enqueue(packet, out _));
        }
    }

    [Fact]
    public void SharedBufferRemainsReadableAfterOtherQueueCloses()
    {
        var budget = new SendBudget(8);
        var a = new SendQueue(); var b = new SendQueue();
        a.Init(4, budget); b.Init(4, budget);
        byte[] expected = { 1, 2, 3, 4 };
        var packet = SendBufferManager.Create(expected);
        Assert.Equal(SendQueue.EnqueueResult.Queued, a.Enqueue(packet, out _));
        Assert.Equal(SendQueue.EnqueueResult.Queued, b.Enqueue(packet, out _));
        a.Close();
        var batch = new List<SendBuffer>();
        Assert.Equal(1, b.DequeueBatch(batch, 1, 4, out int bytes, out _));
        Assert.Same(packet, batch[0]);
        Assert.Equal(expected, batch[0].Data.ToArray());
        b.Complete(bytes); b.Close();
        Assert.Equal(0L, budget.Pending);
    }
}
