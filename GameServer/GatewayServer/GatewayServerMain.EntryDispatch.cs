using System;
using System.Threading;
using System.Threading.Tasks;
using Core.Util;
namespace Game.GatewayServer;
public sealed partial class GatewayServerMain
{
    private async Task<bool> SetEntryDispatchAsync(Guid attempt, ulong character, bool arm)
    {
        var registry = _accountRecoveryRegistry;
        var producer = _accountRecoveryProducer;
        if (registry == null && producer == null) return true;
        if (registry == null || producer == null) return false;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        return await registry.SetEntryDispatchAsync(producer, attempt, character, arm, timeout.Token).ConfigureAwait(false);
    }
    private async Task CloseUndispatchedEntryAsync(Guid attempt, ulong character)
    {
        try
        {
            if (!await SetEntryDispatchAsync(attempt, character, false).ConfigureAwait(false))
                LogThrottle.Warning("gw.entry-close", 5000, "[Gateway] undispatched entry closure unconfirmed: {0}", attempt);
        }
        catch (Exception ex)
        {
            LogThrottle.Warning("gw.entry-close", 5000, "[Gateway] undispatched entry closure failed: {0}", ex.GetType().Name);
        }
    }
}
