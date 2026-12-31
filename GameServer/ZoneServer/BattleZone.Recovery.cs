using System;
using System.Collections.Generic;
using System.Threading;
using Core.Util;
using Game.ZoneCommon;

namespace Game.ZoneServer;

internal enum RecoveryHoldReason { LegacySendUnconfirmed, GatewayLinkLost }
internal sealed record RecoveryHold(PlayerState State, long CapturedAtMs, RecoveryHoldReason Reason);
internal sealed record RecoveryHealthSnapshot(long SampledAtMs, int Orphans, int AgedOrphans,
    int VersionedFinalPending, int OwnedFinalPending, long OldestOrphanMs, bool AdmissionPaused, int RestoredHolds, bool JournalFault);

public sealed partial class BattleZone
{
    // This is an investigation threshold, not an expiry/delete time.
    internal const long RecoveryWarningAgeMs = 60_000;
    // Soft admission threshold. Already admitted players can still be retained during
    // a mass disconnect; never discard their state to meet this threshold.
    internal const int RecoveryAdmissionThreshold = 4096;

    private readonly Dictionary<ulong, RecoveryHold> _orphanStates = new();
    private RecoveryHealthSnapshot _recoveryHealth = new(0, 0, 0, 0, 0, 0, false, 0, false);
    internal RecoveryHealthSnapshot RecoveryHealth => Volatile.Read(ref _recoveryHealth);
    private ZoneRecoveryJournal? _recoveryJournal;
    private readonly HashSet<ulong> _restoredRecoveryIds = new();
    private bool _recoveryJournalFault;

    internal bool RecoveryAdmissionPaused => _recoveryJournalFault || (long)_orphanStates.Count +
        _restoredRecoveryIds.Count + _pendingFinalStates.Count + _ownedFinalStates.Count >= RecoveryAdmissionThreshold;
    private bool IsRecoveryHeld(ulong charId) => _orphanStates.ContainsKey(charId) || _restoredRecoveryIds.Contains(charId);

    // Host calls before zone.Start. Old holds only fence admission; never replay them.
    internal void OpenRecoveryJournal(string root)
    {
        var journal = new ZoneRecoveryJournal(root, ZoneId);
        if (TopologyRuntime.SplitAccountEnabled && journal.Pending.Count != 0)
        {
            journal.Dispose();
            throw new System.IO.InvalidDataException("Unresolved Zone recovery evidence blocks split topology startup; offline inspection required.");
        }
        _recoveryJournal = journal;
        foreach (var record in journal.Pending) _restoredRecoveryIds.Add(record.Payload.State.CharId);
        PublishRecoveryHealth(Environment.TickCount64);
        if (_restoredRecoveryIds.Count != 0)
            LogManager.Warning("[Recovery] zoneId={0} startup unresolved characters={1}; no automatic replay.",
                ZoneId, _restoredRecoveryIds.Count);
    }

    internal void CloseRecoveryJournal()
    {
        _recoveryJournal?.Dispose();
        _recoveryJournal = null;
    }

    // Disk writes are rare recovery/final events, not ordinary autosaves. A storage
    // failure pauses new admission; keep the in-memory snapshot and original ACK path.
    private bool PersistRecovery(RecoveryRecordKind kind, PlayerState state, Guid transfer = default, bool release = false)
    {
        if (_recoveryJournal == null) return true; // Standalone BattleZone tests do not open a host journal.
        try { _recoveryJournal.Persist(kind, state, transfer, release); return true; }
        catch (Exception ex)
        {
            _recoveryJournalFault = true;
            if (ShutdownDraining) _shutdownUnverified = true;
            LogThrottle.Warning("battlezone.recovery-disk-write", 1000,
                "[Recovery] journal persist failed; admission paused. charId={0}, error={1}",
                state.CharId, ex.GetType().Name);
            return false;
        }
    }

    private void ResolveRecovery(RecoveryRecordKind kind, PlayerState state, Guid transfer = default, bool release = false)
    {
        if (_recoveryJournal == null) return;
        try
        {
            // Absence may mean the original disk write failed. The existing ACK is
            // still valid, but the sticky journal fault remains for the operator.
            _recoveryJournal.Resolve(new RecoveryRecordKey(state.CharId, state.OwnershipEpoch,
                state.SaveRevision, transfer, release, kind));
        }
        catch (Exception ex)
        {
            _recoveryJournalFault = true;
            if (ShutdownDraining) _shutdownUnverified = true;
            LogManager.Error("[Recovery] cannot archive verified record. charId={0}, error={1}", state.CharId, ex.GetType().Name);
        }
    }

    internal int UnresolvedJournalRecords => _recoveryJournal?.Pending.Count ?? 0;

    // Called after tick join and transport shutdown. Best effort checkpoint for
    // unconfirmed active snapshots, plus a second chance for earlier disk failures.
    internal bool PersistRecoveryAtStop(bool preserveActive)
    {
        bool ok = true;
        foreach (var hold in _orphanStates.Values)
            ok &= PersistRecovery(RecoveryRecordKind.Orphan, hold.State);
        foreach (var pending in _pendingFinalStates.Values)
            ok &= PersistRecovery(RecoveryRecordKind.VersionedFinal, pending.State);
        foreach (var pending in _ownedFinalStates.Values)
            ok &= PersistRecovery(RecoveryRecordKind.OwnedFinal, pending.Save.State, pending.Save.TransferId, true);
        if (preserveActive || _recoveryJournalFault)
        {
            foreach (var player in _sessionToPlayer.Values)
            {
                if (ShutdownDraining && _shutdownConfirmed.Contains(player.Id) && !player.SaveDirty) continue;
                if (IsRecoveryHeld(player.Id) || _pendingFinalStates.ContainsKey(player.Id) || _ownedFinalStates.ContainsKey(player.Id)) continue;
                try
                {
                    PlayerState state;
                    if (_shutdownSnapshots.TryGetValue(player.Id, out var pending)) state = pending.State;
                    else
                    {
                        state = SnapshotOf(player);
                        state.Interim = true;
                        state.ArrivalZone = 0;
                    }
                    ok &= PersistRecovery(RecoveryRecordKind.ShutdownCheckpoint, state, player.TransferId);
                }
                catch (Exception ex)
                {
                    ok = false;
                    _recoveryJournalFault = true;
                    LogManager.Error("[Recovery] shutdown capture failed. charId={0}, error={1}", player.Id, ex.GetType().Name);
                }
            }
        }
        return ok && !_recoveryJournalFault;
    }

    // Called only on the zone thread. No automatic writeback of ambiguous state.
    // A hold remains local and prevents re-entry until explicit externally verified
    // recovery is verified. The host journal retains the snapshot on disk when available.
    private void RetainRecoveryHold(PlayerState state, RecoveryHoldReason reason)
    {
        if (!_orphanStates.TryAdd(state.CharId, new RecoveryHold(state, Environment.TickCount64, reason)))
            throw new InvalidOperationException("A recovery snapshot is already held for this character.");
        PersistRecovery(RecoveryRecordKind.Orphan, state);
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
            _pendingFinalStates.Count, _ownedFinalStates.Count, oldest, RecoveryAdmissionPaused,
            _restoredRecoveryIds.Count, _recoveryJournalFault);
        Volatile.Write(ref _recoveryHealth, health);
        if (aged != 0 || health.AdmissionPaused)
            LogThrottle.Warning("battlezone.recovery-unresolved", 10000,
                "[Recovery] zoneId={0} held={1} aged={2} oldestMs={3} finalPending={4} ownedPending={5} admissionPaused={6}",
                ZoneId, health.Orphans, aged, oldest, health.VersionedFinalPending,
                health.OwnedFinalPending, health.AdmissionPaused);
    }

    // Read-only zone-thread diagnostic for regression tests/maintenance integration.
    internal bool HasRecoveryHold(ulong charId) => IsRecoveryHeld(charId);
}
