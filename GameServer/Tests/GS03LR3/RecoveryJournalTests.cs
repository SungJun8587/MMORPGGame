using Game.Persistence;
using Game.ZoneCommon;
using Game.ZoneCore;
using Game.ZoneServer;
using Xunit;

namespace Game.Server.GS03LR3.Tests;

public sealed class RecoveryJournalTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "GS04E-" + Guid.NewGuid().ToString("N"));
    private const uint ZoneId = 99;
    private static PlayerState State(ulong revision = 4) => new()
    {
        CharId = 11, HeroId = 1, Level = 1, OwnershipEpoch = 7, SaveRevision = revision,
        HasVitals = true, Hp = 20, Mp = 10
    };

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void ExactRecordSurvivesRestartAndArchiveRetainsEvidence()
    {
        RecoveryRecordKey key;
        Guid id;
        using (var journal = new ZoneRecoveryJournal(_root, ZoneId))
        {
            var r = journal.Persist(RecoveryRecordKind.VersionedFinal, State(), Guid.Empty, false);
            key = r.Key;
            id = r.Id;
            Assert.Equal(id, journal.Persist(r.Kind, State(), Guid.Empty, false).Id);
            var changed = State();
            changed.Exp = 10;
            Assert.Throws<InvalidDataException>(() => journal.Persist(r.Kind, changed, Guid.Empty, false));
        }
        using (var journal = new ZoneRecoveryJournal(_root, ZoneId))
        {
            var r = Assert.Single(journal.Pending);
            Assert.Equal(id, r.Id);
            Assert.True(PlayerSavePayloadHash.CompatibleEqualVersion(State(), r.Payload.State));
            Assert.False(journal.Resolve(key with { Revision = 5 }));
            Assert.True(journal.Resolve(key));
        }
        using (var journal = new ZoneRecoveryJournal(_root, ZoneId))
            Assert.Empty(journal.Pending);
        Assert.Single(Directory.GetFiles(ZoneRecoveryJournal.DirectoryFor(_root, ZoneId), "*.resolved"));
    }

    [Fact]
    public void ExclusiveWriterAndIncompleteTemporaryFileFailClosed()
    {
        using (var journal = new ZoneRecoveryJournal(_root, ZoneId))
            Assert.ThrowsAny<IOException>(() => new ZoneRecoveryJournal(_root, ZoneId));
        File.WriteAllBytes(Path.Combine(ZoneRecoveryJournal.DirectoryFor(_root, ZoneId), "partial.tmp"), new byte[] { 1 });
        Assert.Throws<InvalidDataException>(() => new ZoneRecoveryJournal(_root, ZoneId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DamagedOrTruncatedEvidenceFailsClosed(bool truncate)
    {
        using (var journal = new ZoneRecoveryJournal(_root, ZoneId))
            journal.Persist(RecoveryRecordKind.Orphan, State(), Guid.Empty, false);
        string path = Assert.Single(Directory.GetFiles(ZoneRecoveryJournal.DirectoryFor(_root, ZoneId), "*.hold"));
        byte[] bytes = File.ReadAllBytes(path);
        if (truncate) Array.Resize(ref bytes, bytes.Length - 1);
        else bytes[40] ^= 1;
        File.WriteAllBytes(path, bytes);
        Assert.Throws<InvalidDataException>(() => new ZoneRecoveryJournal(_root, ZoneId));
    }

    [Fact]
    public void OnlyExactOwnedFinalReceiptAndCurrentReleasedVersionMayArchive()
    {
        using var journal = new ZoneRecoveryJournal(_root, ZoneId);
        Guid transfer = Guid.NewGuid();
        var record = journal.Persist(RecoveryRecordKind.OwnedFinal, State(), transfer, true);
        var ownership = new PlayerOwnershipSnapshot(11, 7, 4, transfer, PlayerOwnershipPhase.Released);
        Assert.True(RecoveryVerification.CanResolveOwnedFinal(record, State(), ownership, ownership, true));
        Assert.False(RecoveryVerification.CanResolveOwnedFinal(record, State(), ownership, ownership, false));
        Assert.False(RecoveryVerification.CanResolveOwnedFinal(record, State(5), ownership, ownership, true));
        Assert.False(RecoveryVerification.CanResolveOwnedFinal(record, null, ownership, ownership, true));
        Assert.False(RecoveryVerification.CanResolveOwnedFinal(record, State(), ownership, ownership with { TransferId = Guid.NewGuid() }, true));
        var ordinary = journal.Persist(RecoveryRecordKind.VersionedFinal, State(), Guid.Empty, false);
        Assert.False(RecoveryVerification.CanResolveOwnedFinal(ordinary, State(), ownership, ownership, true));
        Assert.Equal("DbVersionNewer", RecoveryVerification.Compare(ordinary, State(5)));
        var changed = State();
        changed.Exp = 1;
        Assert.Equal("EqualVersionDifferentPayload", RecoveryVerification.Compare(ordinary, changed));
    }

    private sealed class Link : IZoneLink
    {
        public PlayerState? LastSave;
        public void SendToGateway(ReadOnlySpan<byte> packet) { }
        public void SendToClient(ulong id, ReadOnlySpan<byte> packet) { }
        public void SendToClients(ReadOnlySpan<ulong> ids, ReadOnlySpan<byte> packet) { }
        public bool TrySendState(ulong session, in ZoneStateSave save) { LastSave = save.State; return true; }
    }

    private static BattleZone MakeZone(Link? link = null) => new(
        new FieldZoneConfig { Zone = new ZoneConfig { ZoneId = ZoneId, TickIntervalMs = 10, TimerResolutionMs = 0 } },
        link ?? new Link(), new Vec2(100, 100), null, null, new MonsterSystemConfig());

    [Fact]
    public async Task VersionedFinalStaysOnDiskUntilMatchingAck()
    {
        var link = new Link();
        using var zone = MakeZone(link);
        zone.OpenRecoveryJournal(_root);
        try
        {
            Assert.True(zone.Start());
            var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Assert.True(zone.PostControl(_ =>
            {
                try
                {
                    zone.HandleRestore(State());
                    zone.HandleEnter(21, 11, 1);
                    Assert.Equal(1U, zone.PlayerCount);
                    zone.HandleLeave(21, 11);
                    var sent = Assert.IsType<PlayerState>(link.LastSave);
                    Assert.Equal(1, zone.UnresolvedJournalRecords);
                    zone.HandleSaveAck(new ZoneStateSaveAck { CharId = 11, OwnershipEpoch = sent.OwnershipEpoch + 1, SaveRevision = sent.SaveRevision });
                    Assert.Equal(1, zone.UnresolvedJournalRecords);
                    zone.HandleSaveAck(new ZoneStateSaveAck { CharId = 11, OwnershipEpoch = sent.OwnershipEpoch, SaveRevision = sent.SaveRevision });
                    Assert.Equal(0, zone.UnresolvedJournalRecords);
                    done.TrySetResult(true);
                }
                catch (Exception ex) { done.TrySetException(ex); }
            }));
            await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally { zone.Shutdown(); zone.CloseRecoveryJournal(); }
    }

    [Fact]
    public async Task RestoredHoldBlocksOnlyAffectedCharacterAdmission()
    {
        using (var journal = new ZoneRecoveryJournal(_root, ZoneId))
            journal.Persist(RecoveryRecordKind.Orphan, State(), Guid.Empty, false);
        using var zone = MakeZone();
        zone.OpenRecoveryJournal(_root);
        try
        {
            Assert.True(zone.Start());
            var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Assert.True(zone.PostControl(_ =>
            {
                try
                {
                    Assert.True(zone.HasRecoveryHold(11));
                    zone.HandleRestore(State());
                    zone.HandleEnter(21, 11, 1);
                    Assert.Equal(0U, zone.PlayerCount);
                    zone.HandleEnter(22, 12, 1);
                    Assert.Equal(1U, zone.PlayerCount);
                    done.TrySetResult(true);
                }
                catch (Exception ex) { done.TrySetException(ex); }
            }));
            await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally { zone.Shutdown(); zone.CloseRecoveryJournal(); }
    }
}
