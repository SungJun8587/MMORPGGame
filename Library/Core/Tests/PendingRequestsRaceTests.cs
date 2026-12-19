using Core.Net;
using Xunit;

namespace Core.Tests;

public sealed class PendingRequestsRaceTests
{
    [Fact]
    public async Task ResponseAndCancellationAgreeWithRemovalWinner()
    {
        using var pending = new PendingRequests<int>();
        for (int i = 0; i < 500; i++)
        {
            using var cts = new CancellationTokenSource();
            long id = 0;
            var reply = pending.RequestAsync(1, 10000, x => id = x, cts.Token);
            var complete = Task.Run(() => pending.TryComplete(id, 1, 42));
            var cancel = Task.Run(() => cts.Cancel());
            await Task.WhenAll(complete, cancel);
            if (await complete)
                Assert.Equal(42, await reply);
            else
                await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => { await reply; });
            Assert.Equal(0, pending.Count);
            Assert.Equal(0, pending.CountOf(1));
        }
    }

    [Fact]
    public async Task DisposeCompletesOutstandingRequests()
    {
        using var pending = new PendingRequests<int>();
        var reply = pending.RequestAsync(1, 1000, _ => { });
        pending.Dispose();
        var error = await Assert.ThrowsAsync<PendingRequestException>(async () => { await reply; });
        Assert.Equal(PendingFailure.Shutdown, error.Failure);
        Assert.Equal(0, pending.Count);
        Assert.Equal(0, pending.Advance());
    }
}
