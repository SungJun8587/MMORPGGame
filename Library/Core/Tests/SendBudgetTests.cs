using Core.Net;
using Xunit;
namespace Core.Tests;
public sealed class SendBudgetTests
{
    [Fact]
    public void SharedLimitIncludesInFlightAndReleasesOnCompletion()
    {
        var budget = new SendBudget(16);
        var a = new SendQueue(); var b = new SendQueue();
        a.Init(0, budget); b.Init(0, budget);
        var packet = SendBufferManager.Create(new byte[8]);
        Assert.Equal(SendQueue.EnqueueResult.Queued, a.Enqueue(packet, out _));
        var batch = new List<SendBuffer>();
        a.DequeueBatch(batch, 1, 16, out int bytes, out _);
        Assert.Equal(SendQueue.EnqueueResult.Queued, b.Enqueue(packet, out _));
        Assert.Equal(SendQueue.EnqueueResult.Overflow, b.Enqueue(packet, out _));
        Assert.Equal(16L, budget.Pending);
        a.Close(); Assert.Equal(16L, budget.Pending);
        a.Complete(bytes); b.Close(); b.Close();
        Assert.Equal(0L, budget.Pending); Assert.Equal(1L, budget.Rejected);
    }
    [Fact]
    public void ConcurrentQueuesNeverExceedBudget()
    {
        var budget = new SendBudget(64);
        var queues = Enumerable.Range(0, 32).Select(_ => new SendQueue()).ToArray();
        Parallel.ForEach(queues, q => { q.Init(0, budget); q.Enqueue(SendBufferManager.Create(new byte[8]), out _); });
        Assert.Equal(64L, budget.Pending);
        Assert.Equal(24L, budget.Rejected);
        Parallel.ForEach(queues, q => q.Close());
        Assert.Equal(0L, budget.Pending);
    }
}
