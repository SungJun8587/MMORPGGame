using System;
using System.Threading;
using Core.Util;

namespace Game.GatewayServer;

public sealed partial class GatewayServerMain
{
    private long _nextRecoveryDiagnostics;
    private long _accountRecoveryStarted, _accountRecoveryRetried, _accountRecoveryRetired;
    private long _earlyRecoveryStarted, _earlyRecoveryRetried, _earlyRecoveryRetired;
    private long _unifiedRecoveryStarted, _unifiedRecoveryRetried, _unifiedRecoveryRetired;

    // Retired means removed from the registry, not necessarily a successful durable release.
    private void ReportRecoveryDiagnostics(bool force = false)
    {
        long now = Environment.TickCount64;
        if (!force && now < _nextRecoveryDiagnostics) return;
        _nextRecoveryDiagnostics = now + 30000;
        int account = _pendingAccountReleases.Count, early = _earlyUnifiedRestores.Count,
            unified = _unifiedRecovery.Count;
        int accountRunning = Volatile.Read(ref _accountReleaseRunning),
            unifiedRunning = Volatile.Read(ref _unifiedRecoveryRunning);
        if (account == 0 && early == 0 && unified == 0 && accountRunning == 0 && unifiedRunning == 0 &&
            (force || (Interlocked.Read(ref _accountRecoveryStarted) == 0 &&
            Interlocked.Read(ref _earlyRecoveryStarted) == 0 && Interlocked.Read(ref _unifiedRecoveryStarted) == 0))) return;
        LogManager.Info("[Recovery] shutdown={0} account={1} earlyTracked={2} unified={3} accountRunning={4} sharedRunning={5} accountStarted={6} accountRetried={7} accountRetired={8} earlyStarted={9} earlyRetried={10} earlyRetired={11} unifiedStarted={12} unifiedRetried={13} unifiedRetired={14}",
            force, account, early, unified, accountRunning, unifiedRunning,
            Interlocked.Read(ref _accountRecoveryStarted), Interlocked.Read(ref _accountRecoveryRetried), Interlocked.Read(ref _accountRecoveryRetired),
            Interlocked.Read(ref _earlyRecoveryStarted), Interlocked.Read(ref _earlyRecoveryRetried), Interlocked.Read(ref _earlyRecoveryRetired),
            Interlocked.Read(ref _unifiedRecoveryStarted), Interlocked.Read(ref _unifiedRecoveryRetried), Interlocked.Read(ref _unifiedRecoveryRetired));
        if (force && (account != 0 || early != 0 || unified != 0 || accountRunning != 0 || unifiedRunning != 0))
            LogManager.Warning("[Recovery] shutdown with outstanding recovery obligations; no forced ownership release performed.");
    }
}
