using System;

namespace Game.Persistence;

public sealed record JournalOperationEvidence(ulong CharId, ushort HashVersion, byte[]? Hash);
public sealed record JournalVersionEvidence(ulong Epoch, ulong Revision);
public sealed record JournalPayloadEvidence(ulong Epoch, ulong Revision, ushort HashVersion, byte[]? Hash);
public sealed record JournalOwnerEvidence(ulong Epoch, Guid TransferId, PlayerOwnershipPhase Phase);
public sealed record JournalFinalEvidence(ushort HashVersion, byte[]? Hash);

/// <summary>All observations must come from a single read-only DB snapshot.
/// These are historical facts, never ownership authorization.</summary>
public sealed record JournalDatabaseEvidence(JournalOperationEvidence? Operation, JournalVersionEvidence? Version,
    JournalPayloadEvidence? Payload, JournalOwnerEvidence? Owner, bool ProducerBound, JournalFinalEvidence? Final);

public enum JournalRecoveryStatus
{
    NotCompared, InvalidPayload, DatabaseUnavailable, ExactOperationReceipt, ExactFinalReceipt,
    ExactVersionReceipt, ReplayCandidate, PendingSequenceReview, LegacyUnverified, ReceiptConflict,
    ReceiptVersionUnknown, MissingVersion, OwnershipMismatch, StaleVersion, UnverifiedVersion,
    HistoricalFinalNeedsReview, ProducerProofRequired
}

public sealed record JournalRecoveryAssessment(JournalRecoveryStatus Status, string Detail)
{
    // "No blocker observed" is not an authorization to mutate a player or bypass FIFO.
    public bool NoBlockerObserved => Status is JournalRecoveryStatus.ExactOperationReceipt
        or JournalRecoveryStatus.ExactFinalReceipt or JournalRecoveryStatus.ExactVersionReceipt
        or JournalRecoveryStatus.ReplayCandidate;
    public bool HistoricalCommitProven => Status is JournalRecoveryStatus.ExactOperationReceipt
        or JournalRecoveryStatus.ExactFinalReceipt or JournalRecoveryStatus.ExactVersionReceipt
        or JournalRecoveryStatus.HistoricalFinalNeedsReview;
}

public static class JournalRecoveryAnalysis
{
    /// <summary>Mirror the conservative GS01DB startup gates, without executing a save.
    /// Later FIFO entries are evaluated independently against the same snapshot and must
    /// be checked again at actual replay time. Missing proof never implies rollback.</summary>
    public static JournalRecoveryAssessment Assess(PlayerJournalRecord record, JournalDatabaseEvidence evidence)
    {
        var state = record.State;
        if (evidence.Operation is { } op)
        {
            // The old format does not consume operation receipts during replay.
            if (!record.RequiresReceipt || op.CharId != state.CharId)
                return new(JournalRecoveryStatus.ReceiptConflict, "Unexpected operation receipt or character ID mismatch.");
            ushort expectedVersion = record.Producer == null ? PlayerJournalRecord.HashVersion : PlayerJournalRecord.FencedHashVersion;
            if (op.HashVersion != expectedVersion)
                return new(JournalRecoveryStatus.ReceiptVersionUnknown, "Operation receipt hash format differs.");
            byte[] expectedHash = record.Producer == null
                ? PlayerJournalRecord.ComputeReceiptHash(state,record.TransferId,record.Release)
                : PlayerJournalRecord.ComputeFencedReceiptHash(state,record.TransferId,record.Release,record.Producer);
            if (!PlayerSavePayloadHash.Matches(op.Hash, expectedHash))
                return new(JournalRecoveryStatus.ReceiptConflict, "Operation ID exists but complete payload hash differs.");
            return new(JournalRecoveryStatus.ExactOperationReceipt, "Exact operation receipt proves a historical commit; normal replay resolves it without reapplying the state.");
        }

        if (record.Producer != null)
            return new(JournalRecoveryStatus.ProducerProofRequired, "Fenced operation has no exact receipt; producer identity, current transfer and external writer fence require review.");
        if (!PlayerSavePayloadHash.IsVersioned(state))
            return new(JournalRecoveryStatus.LegacyUnverified, "Zero/zero version without exact operation proof is blocked on startup.");

        bool owned = record.TransferId != Guid.Empty;
        bool exactFinal = false;
        if (record.Release && evidence.Final is { } final)
        {
            if (final.HashVersion != 1)
                return new(JournalRecoveryStatus.ReceiptVersionUnknown, "Unknown final-save receipt hash version.");
            exactFinal = PlayerSavePayloadHash.Matches(final.Hash, FinalSaveReceiptHash.Compute(state, record.TransferId));
            if (!exactFinal) return new(JournalRecoveryStatus.ReceiptConflict, "Final-save receipt payload hash differs.");
            // GS01DA and older final records explicitly consume historical proof, even
            // after the live ownership epoch has advanced.
            if (!record.RequiresReceipt)
                return new(JournalRecoveryStatus.ExactFinalReceipt, "Legacy owned final has exact historical final-save proof.");
        }

        if (evidence.Version is not { } current)
            return exactFinal
                ? new(JournalRecoveryStatus.HistoricalFinalNeedsReview, "Final commit exists but current version is missing; operation receipt is absent.")
                : new(JournalRecoveryStatus.MissingVersion, "No committed version row; a versioned request cannot establish ownership.");
        if (current.Epoch != state.OwnershipEpoch)
            return exactFinal
                ? new(JournalRecoveryStatus.HistoricalFinalNeedsReview, "Final commit exists but ownership epoch changed; operation receipt is absent.")
                : current.Epoch > state.OwnershipEpoch
                    ? new(JournalRecoveryStatus.StaleVersion, "Database ownership epoch is newer.")
                    : new(JournalRecoveryStatus.OwnershipMismatch, "Requested ownership epoch has not been granted.");

        if (owned)
        {
            if (evidence.ProducerBound || evidence.Owner is not { } owner || owner.Epoch != state.OwnershipEpoch ||
                owner.TransferId != record.TransferId)
                return exactFinal
                    ? new(JournalRecoveryStatus.HistoricalFinalNeedsReview, "Final commit exists but current transfer/producer does not match journal replay.")
                    : new(JournalRecoveryStatus.OwnershipMismatch, "Transfer, owner epoch or producer binding does not authorize this journal path.");

            if (record.Release)
            {
                if (owner.Phase == PlayerOwnershipPhase.Released && current.Revision == state.SaveRevision && exactFinal)
                    return new(JournalRecoveryStatus.ExactFinalReceipt, "Current released owner and exact final receipt match the request.");
                if (exactFinal)
                    return new(JournalRecoveryStatus.HistoricalFinalNeedsReview, "Final commit exists but current phase/version does not match final replay.");
                if (owner.Phase != PlayerOwnershipPhase.Releasing)
                    return new(JournalRecoveryStatus.OwnershipMismatch, "Final replay requires the Releasing phase or an exact released receipt.");
                if (current.Revision >= state.SaveRevision)
                    return new(JournalRecoveryStatus.StaleVersion, "Final request must advance the committed revision.");
            }
            else if (owner.Phase != PlayerOwnershipPhase.Active)
                return new(JournalRecoveryStatus.OwnershipMismatch, "Interim owned replay requires the Active phase.");
        }
        else if (evidence.Owner != null || evidence.ProducerBound)
            return new(JournalRecoveryStatus.OwnershipMismatch, "Ordinary journal save cannot bypass managed character ownership.");

        if (current.Revision > state.SaveRevision)
            return new(JournalRecoveryStatus.StaleVersion, "Database save revision is newer.");
        if (current.Revision < state.SaveRevision)
            return new(JournalRecoveryStatus.ReplayCandidate, "Requested revision is newer within the matching epoch; actual writer must recheck ownership and apply in FIFO order.");

        if (evidence.Payload is not { } payload || payload.Epoch != current.Epoch || payload.Revision != current.Revision)
            return new(JournalRecoveryStatus.UnverifiedVersion, "Equal version has no exact persisted payload receipt.");
        if (payload.HashVersion != PlayerSavePayloadHash.HashVersion)
            return new(JournalRecoveryStatus.ReceiptVersionUnknown, "Unknown latest-payload receipt hash version.");
        if (!PlayerSavePayloadHash.Matches(payload.Hash, PlayerSavePayloadHash.Compute(state)))
            return new(JournalRecoveryStatus.ReceiptConflict, "Equal version exists but full payload hash differs.");
        return new(JournalRecoveryStatus.ExactVersionReceipt, "Current version and exact full payload receipt match.");
    }
}
