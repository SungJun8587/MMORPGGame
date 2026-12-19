using Core.Net;
using Xunit;

namespace Core.Tests;

public sealed class SendQueueStressTests
{
    [Fact]
    public void ClosedQueueRejectsEvenOversizedBuffer()
    {
        var queue = new SendQueue();
        queue.Init(4);
        queue.Close();
        Assert.Equal(SendQueue.EnqueueResult.Rejected,
            queue.Enqueue(SendBufferManager.Create(new byte[8]), out bool start));
        Assert.False(start);
        Assert.False(queue.TryBeginCloseAfterSend(out _));
        Assert.Equal(0L, queue.PendingBytes);
    }

    [Fact]
    public async Task ConcurrentEnqueueAndCloseLeavesNoPendingBytes()
    {
        for (int round = 0; round < 50; round++)
        {
            var queue = new SendQueue();
            queue.Init(0);
            using var gate = new ManualResetEventSlim();
            var producers = Enumerable.Range(0, 4).Select(producer => Task.Run(() =>
            {
                gate.Wait();
                for (int i = 0; i < 200; i++) queue.Enqueue(SendBufferManager.Create(new byte[8]), out _);
            })).ToArray();
            var closer = Task.Run(() => { gate.Wait(); queue.Close(); });
            gate.Set();
            await Task.WhenAll(producers.Append(closer)).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(0L, queue.PendingBytes);
            Assert.Equal(SendQueue.EnqueueResult.Rejected, queue.Enqueue(SendBufferManager.Create(new byte[8]), out _));
        }
    }
}
