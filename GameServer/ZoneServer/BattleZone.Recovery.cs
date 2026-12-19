using System;
using System.Collections.Generic;
using System.Threading;
using Core.Util;
using Game.ZoneCommon;

namespace Game.ZoneServer;

internal enum RecoveryHoldReason { LegacySendUnconfirmed, GatewayLinkLost }
internal sealed record RecoveryHold(PlayerState State, long CapturedAtMs, RecoveryHoldReason Reason);
internal sealed record RecoveryHealthSnapshot(long SampledAtMs, int Orphans, int AgedOrphans,
    int VersionedFinalPending, int OwnedFinalPending, long OldestOrphanMs, bool AdmissionPaused);

public sealed partial class BattleZone
{
    // This is an investigation threshold, not an expiry/delete time.
    internal const long RecoveryWarningAgeMs = 60_000;
    // Soft admission threshold. Already admitted players can still be retained during
    // a mass disconnect; never discard their state to meet this threshold.
    internal const int RecoveryAdmissionThreshold = 4096;

    private readonly Dictionary<ulong, RecoveryHold> _orphanStates = new();
    private RecoveryHealthSnapshot _recoveryHealth = new(0, 0, 0, 0, 0, 0, false);
    internal RecoveryHealthSnapshot RecoveryHealth => Volatile.Read(ref _recoveryHealth);
    internal bool RecoveryAdmissionPaused => (long)_orphanStates.Count + _pendingFinalStates.Count +
        _ownedFinalStates.Count >= RecoveryAdmissionThreshold;

    // Called only on the zone thread. No automatic writeback of ambiguous state.
    // A hold remains local and prevents re-entry until explicit externally verified
    // recovery is implemented. It is not a durable backup.
    private void RetainRecoveryHold(PlayerState state, RecoveryHoldReason reason)
    {
        if (!_orphanStates.TryAdd(state.CharId, new RecoveryHold(state, Environment.TickCount64, reason)))
            throw new InvalidOperationException("A recovery snapshot is already held for this character.");
        if (ShutdownDraining) _shutdownUnverified = true;
        LogThrottle.Warning("battlezone.recovery-hold", 1000,
            "[Recovery] zoneId={0} unresolved snapshot retained. charId={1}, reason={2}",
            ZoneId, state.CharId, reason);
    }

    // Legacy API name retained for registration and periodic save callers.
    // Only exact-source, versioned pending finals may use the existing retry protocol.
    // Orphan payloads are never replayed based on endpoint or elapsed time.
    public void FlushOrphanStates()
    {
        if (ShutdownDraining && _orphanStates.Count != 0) _shutdownUnverified = true;
        try { RetryFinalStates(); }
        finally { PublishRecoveryHealth(Environment.TickCount64); }
    }

    internal void PublishRecoveryHealth(long now)
    {
        int aged = 0;
        long oldest = 0;
        foreach (var hold in _orphanStates.Values)
        {
            long age = Math.Max(0, now - hold.CapturedAtMs);
            oldest = Math.Max(oldest, age);
            if (age >= RecoveryWarningAgeMs) aged++;
        }
        var health = new RecoveryHealthSnapshot(now, _orphanStates.Count, aged,
            _pendingFinalStates.Count, _ownedFinalStates.Count, oldest, RecoveryAdmissionPaused);
        Volatile.Write(ref _recoveryHealth, health);
        if (aged != 0 || health.AdmissionPaused)
            LogThrottle.Warning("battlezone.recovery-unresolved", 10000,
                "[Recovery] zoneId={0} held={1} aged={2} oldestMs={3} finalPending={4} ownedPending={5} admissionPaused={6}",
                ZoneId, health.Orphans, aged, oldest, health.VersionedFinalPending,
                health.OwnedFinalPending, health.AdmissionPaused);
    }

    // Read-only zone-thread diagnostic for regression tests/maintenance integration.
    internal bool HasRecoveryHold(ulong charId) => _orphanStates.ContainsKey(charId);
}
