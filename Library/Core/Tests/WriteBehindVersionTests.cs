using Core.Util;
using Xunit;

namespace Core.Tests;

public sealed class WriteBehindVersionTests
{
    [Fact]
    public void OlderQueuedValueDoesNotReplaceNewer()
    {
        int saved = 0;
        using var worker = new WriteBehindWorker<int, int>("version", (batch, _) => saved = batch[0].Value, (_, value, _) => saved = value, flushIntervalMs: 60000, compareVersion: (a, b) => a.CompareTo(b));
        Assert.True(worker.Enqueue(1, 8));
        Assert.True(worker.Enqueue(1, 6));
        Assert.True(worker.TryGetPending(1, out int pending));
        Assert.Equal(8, pending);
        Assert.True(worker.FlushKeyWithoutLoss(1, 5000));
        Assert.Equal(8, saved);
    }

    [Fact]
    public void OlderInflightValueCannotSupersedeFailedWrite()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        int saved = 0;
        using var worker = new WriteBehindWorker<int, int>("version", (batch, _) =>
        {
            entered.Set();
            if (!release.Wait(5000)) throw new TimeoutException();
            throw new InvalidOperationException("batch failure");
        }, (_, value, _) => saved = value, flushIntervalMs: 10, compareVersion: (a, b) => a.CompareTo(b));
        try
        {
            Assert.True(worker.Enqueue(1, 8));
            Assert.True(entered.Wait(5000));
            Assert.True(worker.Enqueue(1, 6));
            Assert.True(worker.TryGetPending(1, out int pending));
            Assert.Equal(8, pending);
            Assert.False(worker.FlushKeyWithoutLoss(1, 0));
        }
        finally { release.Set(); }
        Assert.True(worker.FlushKeyWithoutLoss(1, 5000));
        Assert.Equal(8, saved);
    }

    [Fact]
    public void MaxPendingRejectsOnlyNewKeys()
    {
        using var release = new ManualResetEventSlim();
        using var saving = new ManualResetEventSlim();
        int saved = 0;
        using var worker = new WriteBehindWorker<int, int>("cap", (batch, _) =>
        {
            saving.Set();
            release.Wait(5000);
            Interlocked.Add(ref saved, batch.Count);
        }, (_, _, _) => { }, flushIntervalMs: 10, batchSize: 1, maxPending: 2);
        Assert.True(worker.Enqueue(1, 1));
        Assert.True(saving.Wait(5000));         // 1 은 저장 중
        Assert.True(worker.Enqueue(2, 1));
        Assert.False(worker.Enqueue(3, 1));     // 대기 + 저장 중 = 2
        Assert.True(worker.Enqueue(2, 2));
        Assert.True(worker.Enqueue(1, 2));      // 저장 중인 키의 갱신
        Assert.Equal(2, worker.Pending);
        Assert.Equal(1L, worker.Rejected);
        release.Set();
        Assert.True(worker.Flush(5000));
        Assert.True(worker.Enqueue(3, 1));
    }
}
