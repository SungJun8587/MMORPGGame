using Game.Persistence;
using Game.ZoneCommon;
using Xunit;

namespace Game.Persistence.Tests;

public sealed class GS01DCRecoveryAnalysisTests
{
    private static PlayerJournalRecord Record(ulong epoch = 1, ulong revision = 3,
        Guid transfer = default, bool release = false, bool requiresReceipt = true)
    {
        var state = new PlayerState { CharId = 7, OwnershipEpoch = epoch, SaveRevision = revision,
            Interim = !release, Level = 5 };
        state.Wallet.Add(new(1, 7));
        return new PlayerJournalRecord(state, transfer, release, requiresReceipt);
    }

    private static JournalDatabaseEvidence Db(JournalVersionEvidence? version = null,
        JournalPayloadEvidence? payload = null, JournalOwnerEvidence? owner = null,
        JournalOperationEvidence? operation = null, JournalFinalEvidence? final = null, bool producer = false)
        => new(operation, version, payload, owner, producer, final);

    private static JournalRecoveryStatus Status(PlayerJournalRecord r, JournalDatabaseEvidence db)
        => JournalRecoveryAnalysis.Assess(r, db).Status;

    [Fact]
    public void ExactOperationReceiptIsHistoricalProofEvenAfterEpochAdvance()
    {
        var r = Record();
        byte[] hash = PlayerJournalRecord.ComputeReceiptHash(r.State, r.TransferId, r.Release);
        var receipt = new JournalOperationEvidence(7, PlayerJournalRecord.HashVersion, hash);
        var db = Db(new(9, 10), operation: receipt, producer: true);
        Assert.Equal(JournalRecoveryStatus.ExactOperationReceipt, Status(r, db));
        Assert.Equal(JournalRecoveryStatus.ReceiptConflict, Status(r, db with { Operation = receipt with { CharId = 8 } }));
        Assert.Equal(JournalRecoveryStatus.ReceiptVersionUnknown, Status(r, db with { Operation = receipt with { HashVersion = 99 } }));
        Assert.Equal(JournalRecoveryStatus.ReceiptConflict, Status(r, db with { Operation = receipt with { Hash = new byte[32] } }));
        Assert.Equal(JournalRecoveryStatus.ReceiptConflict, Status(r with { RequiresReceipt = false }, db));
    }

    [Fact]
    public void LegacyMissingProofNeverImpliesRollbackOrReplay()
    {
        var r = Record(0, 0);
        Assert.Equal(JournalRecoveryStatus.LegacyUnverified, Status(r, Db(new(0, 0))));
        Assert.Equal(JournalRecoveryStatus.LegacyUnverified, Status(r with { RequiresReceipt = false }, Db()));
        var receipt = new JournalOperationEvidence(r.State.CharId, PlayerJournalRecord.HashVersion,
            PlayerJournalRecord.ComputeReceiptHash(r.State, Guid.Empty, false));
        Assert.Equal(JournalRecoveryStatus.ExactOperationReceipt, Status(r, Db(operation: receipt)));
    }

    [Fact]
    public void EqualRevisionRequiresExactPayloadAndVersionReceipt()
    {
        var r = Record();
        var payload = new JournalPayloadEvidence(1, 3, PlayerSavePayloadHash.HashVersion, PlayerSavePayloadHash.Compute(r.State));
        Assert.Equal(JournalRecoveryStatus.ExactVersionReceipt, Status(r, Db(new(1, 3), payload)));
        Assert.Equal(JournalRecoveryStatus.UnverifiedVersion, Status(r, Db(new(1, 3))));
        Assert.Equal(JournalRecoveryStatus.UnverifiedVersion, Status(r, Db(new(1, 3), payload with { Revision = 2 })));
        Assert.Equal(JournalRecoveryStatus.ReceiptVersionUnknown, Status(r, Db(new(1, 3), payload with { HashVersion = 0 })));
        Assert.Equal(JournalRecoveryStatus.ReceiptConflict, Status(r, Db(new(1, 3), payload with { Hash = new byte[32] })));
    }

    [Fact]
    public void HigherRevisionIsOnlyCandidateAndManagedOrdinaryWritesAreBlocked()
    {
        var r = Record();
        var candidate = JournalRecoveryAnalysis.Assess(r, Db(new(1, 2)));
        Assert.Equal(JournalRecoveryStatus.ReplayCandidate, candidate.Status);
        Assert.False(candidate.HistoricalCommitProven);
        Assert.Equal(JournalRecoveryStatus.StaleVersion, Status(r, Db(new(1, 4))));
        Assert.Equal(JournalRecoveryStatus.StaleVersion, Status(r, Db(new(2, 1))));
        Assert.Equal(JournalRecoveryStatus.OwnershipMismatch, Status(r, Db(new(0, 0))));
        Assert.Equal(JournalRecoveryStatus.MissingVersion, Status(r, Db()));
        Assert.Equal(JournalRecoveryStatus.OwnershipMismatch, Status(r, Db(new(1, 2), owner: new(1, Guid.NewGuid(), PlayerOwnershipPhase.Active))));
    }

    [Fact]
    public void OwnedInterimMustMatchExactActiveTransferAndNoProducerBinding()
    {
        Guid transfer = Guid.NewGuid();
        var r = Record(transfer: transfer);
        var owner = new JournalOwnerEvidence(1, transfer, PlayerOwnershipPhase.Active);
        Assert.Equal(JournalRecoveryStatus.ReplayCandidate, Status(r, Db(new(1, 2), owner: owner)));
        Assert.Equal(JournalRecoveryStatus.OwnershipMismatch, Status(r, Db(new(1, 2), owner: owner, producer: true)));
        Assert.Equal(JournalRecoveryStatus.OwnershipMismatch, Status(r, Db(new(1, 2), owner: owner with { Phase = PlayerOwnershipPhase.Restoring })));
        Assert.Equal(JournalRecoveryStatus.OwnershipMismatch, Status(r, Db(new(1, 2), owner: owner with { TransferId = Guid.NewGuid() })));
    }

    [Fact]
    public void HistoricalFinalProofIsNotNewTransferAuthorization()
    {
        Guid transfer = Guid.NewGuid();
        var final = Record(transfer: transfer, release: true);
        var proof = new JournalFinalEvidence(1, FinalSaveReceiptHash.Compute(final.State, transfer));
        var released = new JournalOwnerEvidence(1, transfer, PlayerOwnershipPhase.Released);
        var advanced = Db(new(2, 0), owner: new(2, Guid.NewGuid(), PlayerOwnershipPhase.Reserved), final: proof);
        Assert.Equal(JournalRecoveryStatus.HistoricalFinalNeedsReview, Status(final, advanced));
        Assert.Equal(JournalRecoveryStatus.ExactFinalReceipt, Status(final with { RequiresReceipt = false }, advanced));
        Assert.Equal(JournalRecoveryStatus.ExactFinalReceipt, Status(final, Db(new(1, 3), owner: released, final: proof)));
        Assert.Equal(JournalRecoveryStatus.ReceiptConflict, Status(final, Db(new(1, 3), owner: released, final: proof with { Hash = new byte[32] })));
        Assert.Equal(JournalRecoveryStatus.HistoricalFinalNeedsReview, Status(final, Db(new(1, 3), owner: released, final: proof, producer: true)));
        Assert.Equal(JournalRecoveryStatus.ReplayCandidate, Status(final, Db(new(1, 2), owner: released with { Phase = PlayerOwnershipPhase.Releasing })));
        Assert.Equal(JournalRecoveryStatus.StaleVersion, Status(final, Db(new(1, 3), owner: released with { Phase = PlayerOwnershipPhase.Releasing })));
    }
}
