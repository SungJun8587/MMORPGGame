using System;

namespace Game.ZoneServer;

// Zone-thread-only state. Timestamps are monotonic milliseconds, never simulation time.
// This tracks scheduling/receipts, not the persistent payload or owned-final protocol.
internal struct AutoSaveSchedule
{
    internal const long AckTimeoutMs = 10_000;
    internal const long MaxBackoffMs = 30_000;
    internal const long DirtyWarningMs = 60_000;

    internal bool Dirty { get; private set; }
    internal long DirtySinceMs { get; private set; }
    internal long DueMs { get; private set; }
    internal bool WaitingAck { get; private set; }
    internal ulong PendingRevision { get; private set; }
    internal long SentAtMs { get; private set; }
    internal int Failures { get; private set; }

    internal void MarkDirty(long now, ulong charId)
    {
        if (Dirty) return;
        Dirty = true;
        DirtySinceMs = now;
        // Spread initial ordinary saves across the original 30-second target.
        DueMs = now + (long)(1 + charId % 30) * 1_000;
    }

    internal bool CanAttempt(long now, bool immediate)
        => Dirty && (now >= DueMs || (immediate && Failures == 0));

    internal bool IsAckTimedOut(long now) => WaitingAck && now >= DueMs;

    internal void NoteAckTimeout()
    {
        if (WaitingAck)
        {
            WaitingAck = false;
            Failures = Math.Min(Failures + 1, 5);
        }
    }

    internal void RecordSendFailure(long now)
    {
        WaitingAck = false;
        PendingRevision = 0;
        Failures = Math.Min(Failures + 1, 5);
        DueMs = now + Math.Min(MaxBackoffMs, 2_000L << (Failures - 1));
    }

    internal void RecordVersionedSend(long now, ulong revision)
    {
        WaitingAck = true;
        PendingRevision = revision;
        SentAtMs = now;
        // After failures, give the latest accepted request a bounded longer ACK window.
        DueMs = now + Math.Min(MaxBackoffMs, AckTimeoutMs << Math.Min(Failures, 2));
    }

    // Caller has already checked ownership epoch, connection, and save revision.
    // A receipt for an earlier mutation is useful telemetry but must not clean newer data.
    internal bool TryAcknowledge(long now, ulong revision, bool sameMutation, out long latencyMs)
    {
        latencyMs = 0;
        if (!WaitingAck || revision == 0 || PendingRevision != revision) return false;
        latencyMs = Math.Max(0, now - SentAtMs);
        WaitingAck = false;
        PendingRevision = 0;
        Failures = 0;
        if (sameMutation) Clear();
        else DueMs = now;
        return true;
    }

    internal void Clear() => this = default;
}
