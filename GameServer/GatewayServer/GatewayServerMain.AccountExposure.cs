using System;
using System.Threading;
using System.Threading.Tasks;

namespace Game.GatewayServer;

public sealed partial class GatewayServerMain
{
    // Called by the single admission coordinator before any branch can expose state.
    // No database I/O under ZoneLock or _accountSessionLock.
    private async Task<bool> PersistAccountExposureAsync(GatewayClientSession client, ulong character, Guid entryAttemptId)
    {
        var registry = _accountRecoveryRegistry;
        var producer = _accountRecoveryProducer;
        if (registry == null) return true;
        if (producer == null || !_retainExposedClaims) return false;
        Guid owner;
        ulong account;
        lock (_accountSessionLock)
        {
            account = client.AccountId;
            if (account == 0 || !_worldClaimOwners.TryGetValue(client, out owner)) return false;
        }
        if (!IsCurrentEnterClient(client, character)) return false;
        var evidence = new RecoveryIdentity(owner, producer.ServerId, producer.InstanceEpoch,
            producer.InstanceId, RecoveryKind.AccountRelease, account, owner, _accountRecoveryWorld,
            0, Guid.Empty, 0, Guid.Empty);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        if (!await registry.MarkAccountExposureAsync(producer, evidence, character, timeout.Token, entryAttemptId).ConfigureAwait(false)) return false;
        lock (_accountSessionLock)
        {
            return ReferenceEquals(registry, _accountRecoveryRegistry) &&
                ReferenceEquals(producer, _accountRecoveryProducer) && client.AccountId == account &&
                _worldClaimOwners.TryGetValue(client, out var current) && current == owner &&
                IsCurrentEnterClient(client, character);
        }
    }
}
