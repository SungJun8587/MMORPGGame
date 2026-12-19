using System;
using System.Threading;
using Core.Util;
using Game.ZoneCommon;

namespace Game.ZoneServer;

// Immutable publication from the zone thread, read by the link/metrics thread.
internal sealed record SaveHealthSnapshot(
    long SampledAtMs, int Dirty, int AwaitingAck, int Overdue,
    long OldestDirtyMs, long OldestAckWaitMs, long Attempts, long Retries,
    long SendFailures, long AckTimeouts, long ConfirmedAcks,
    long LegacySent, long Unsupported, long AckLastMs, long AckMaxMs);

public sealed partial class BattleZone
{
    private const long SaveSweepIntervalMs = 1_000;
    private const int MaxScheduledSendsPerSweep = 64;
    private long _nextSaveSweepMs;
    private int _saveCursor;
    private long _saveAttempts, _saveRetries, _saveSendFailures, _saveAckTimeouts;
    private long _saveConfirmedAcks, _saveLegacySent, _saveUnsupported, _saveAckLastMs, _saveAckMaxMs;
    private SaveHealthSnapshot _saveHealth = new(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);

    internal SaveHealthSnapshot SaveHealth => Volatile.Read(ref _saveHealth);

    // Immediate gameplay saves keep their existing mutation semantics. Ordinary scheduling
    // and retries never create a fake gameplay mutation.
    private void SaveNow(ZonePlayer player)
    {
        player.SaveDirty = true;
        TryScheduledSave(player, Environment.TickCount64, immediate: true);
    }

    internal bool TryScheduledSave(ZonePlayer player, long now, bool immediate)
    {
        if (ShutdownDraining || player.IsLeaving || !player.SaveDirty ||
            !player.SaveSchedule.CanAttempt(now, immediate)) return false;

        if (player.SaveSchedule.IsAckTimedOut(now))
        {
            _saveAckTimeouts++;
            player.SaveSchedule.NoteAckTimeout();
        }
        if (player.SaveSchedule.Failures != 0) _saveRetries++;
        _saveAttempts++;
        if (player.OwnershipEpoch != 0 && !_link.SupportsVersionedInterimSave)
        {
            // Do not send an unauthorized interim packet to a final-only Gateway wire.
            _saveUnsupported++;
            player.SaveSchedule.RecordSendFailure(now);
            return true;
        }
        bool sent = false;
        try
        {
            // Use a fresh monotonic save revision (even for retries). Equal-version
            // interim retransmission is not guaranteed to generate a new durable receipt.
            PlayerState st = SnapshotOf(player);
            st.ArrivalZone = 0;
            st.Interim = true;
            if (player.TransferId != Guid.Empty)
            {
                var owned = new ZoneOwnedSave { State = st, TransferId = player.TransferId, Release = false };
                Span<byte> packet = stackalloc byte[ZoneOwnedSave.PacketSize];
                owned.Write(packet);
                sent = _link.TrySendClientState(player.ClientSessionId, packet);
            }
            else
                sent = _link.TrySendState(player.ClientSessionId, new ZoneStateSave { State = st });

            if (sent)
            {
                if (st.OwnershipEpoch == 0)
                {
                    // Legacy has no commit ACK. This is transport acceptance only.
                    _saveLegacySent++;
                    player.SaveDirty = false;
                }
                else
                {
                    player.LastSentSaveRevision = st.SaveRevision;
                    player.LastSentMutationRevision = player.MutationRevision;
                    player.SaveSchedule.RecordVersionedSend(now, st.SaveRevision);
                }
            }
        }
        catch (Exception ex)
        {
            // Keep dirty when capture or transport fails. Never claim a committed save.
            sent = false;
            LogThrottle.Warning("battlezone.autosave-send-exception", 5000,
                "[SaveHealth] save attempt exception: {0}", ex.GetType().Name);
        }
        if (!sent)
        {
            _saveSendFailures++;
            player.SaveSchedule.RecordSendFailure(now);
        }
        return true; // attempted (including failed attempts), counts against sweep budget
    }

    // This runs after the existing exact route/epoch/revision checks. Shutdown uses
    // its own immutable snapshot verification; do not confuse these receipts.
    private void AcceptActiveSaveReceipt(ZonePlayer player, ulong revision)
    {
        bool sameMutation = player.LastSentMutationRevision == player.MutationRevision;
        if (ShutdownDraining)
        {
            if (sameMutation)
            {
                player.SaveDirty = false;
                ConfirmShutdownSnapshot(player);
            }
            return;
        }
        if (!player.SaveSchedule.TryAcknowledge(Environment.TickCount64, revision, sameMutation, out long latency))
            return;
        _saveConfirmedAcks++;
        _saveAckLastMs = latency;
        _saveAckMaxMs = Math.Max(_saveAckMaxMs, latency);
        if (sameMutation) player.SaveDirty = false;
    }

    private void AutoSave()
    {
        long now = Environment.TickCount64;
        if (now < _nextSaveSweepMs) return;
        _nextSaveSweepMs = now + SaveSweepIntervalMs;

        // Keep final/orphan retries on their existing separate path.
        try { FlushOrphanStates(); }
        catch (Exception e) { LogUpdateFailure("final-retry", e); }

        int count = _sessionToPlayer.Count;
        if (count != 0)
        {
            int start = _saveCursor % count;
            int budget = MaxScheduledSendsPerSweep;
            int next = start;
            ScanSaveRange(start, count, now, ref budget, ref next);
            if (budget != 0 && start != 0)
                ScanSaveRange(0, start, now, ref budget, ref next);
            _saveCursor = next % count;
        }
        else _saveCursor = 0;

        PublishSaveHealth(now);
    }

    // Rotate over live players, not just due ones, so a saturated early dictionary
    // segment cannot permanently starve the rest. No per-sweep candidate allocation.
    private void ScanSaveRange(int start, int end, long now, ref int budget, ref int next)
    {
        int index = 0;
        foreach (ZonePlayer player in _sessionToPlayer.Values)
        {
            if (index >= end || budget == 0) break;
            int current = index++;
            if (current < start) continue;
            next = index;
            if (TryScheduledSave(player, now, immediate: false)) --budget;
        }
    }

    private void PublishSaveHealth(long now)
    {
        int dirty = 0, awaiting = 0, overdue = 0;
        long oldestDirty = 0, oldestAck = 0;
        foreach (ZonePlayer p in _sessionToPlayer.Values)
        {
            if (p.IsLeaving || !p.SaveDirty) continue;
            ++dirty;
            long age = Math.Max(0, now - p.SaveSchedule.DirtySinceMs);
            oldestDirty = Math.Max(oldestDirty, age);
            if (age >= AutoSaveSchedule.DirtyWarningMs) ++overdue;
            if (p.SaveSchedule.WaitingAck)
            {
                ++awaiting;
                oldestAck = Math.Max(oldestAck, Math.Max(0, now - p.SaveSchedule.SentAtMs));
            }
        }
        Volatile.Write(ref _saveHealth, new SaveHealthSnapshot(now, dirty, awaiting, overdue,
            oldestDirty, oldestAck, _saveAttempts, _saveRetries, _saveSendFailures,
            _saveAckTimeouts, _saveConfirmedAcks, _saveLegacySent, _saveUnsupported, _saveAckLastMs, _saveAckMaxMs));
        if (overdue != 0)
            LogThrottle.Warning("battlezone.autosave-dirty-overdue", 10000,
                "[SaveHealth] zoneId={0} overdue={1} oldestDirtyMs={2} awaitingAck={3}",
                ZoneId, overdue, oldestDirty, awaiting);
    }
}
