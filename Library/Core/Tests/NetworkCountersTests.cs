using Core.Net;
using Xunit;
namespace Core.Tests;
public sealed class NetworkCountersTests
{
    [Fact]
    public void ConcurrentIoCountersRemainAfterClose()
    {
        var core = new ServiceCore(new NetServiceOptions());
        core.OnSessionStarted();
        Parallel.For(0, 1000, _ => { core.RecordReceived(4); core.RecordSent(8); });
        var before = core.GetCounters(12, 2);
        Assert.Equal(4000L, before.ReceivedBytes);
        Assert.Equal(8000L, before.SentBytes);
        Assert.Equal(1L, before.ActiveSessions);
        core.OnSessionClosed(4000, 8000);
        var after = core.GetCounters(0, 2);
        Assert.Equal(before.ReceivedBytes, after.ReceivedBytes);
        Assert.Equal(before.SentBytes, after.SentBytes);
        Assert.Equal(0L, after.ActiveSessions);
        Assert.Equal(0L, after.PendingSendBytes);
        Assert.Equal(2L, after.SendBudgetRejections);
    }
}
