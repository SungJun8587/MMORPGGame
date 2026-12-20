using Game.Persistence;
using Game.ZoneCommon;
using Game.ZoneServer;
using Xunit;

namespace Game.Server.GS03LR3.Tests;

public sealed class RecoveryFaultTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "GS04F-" + Guid.NewGuid().ToString("N"));
    private static PlayerState State(ulong id, ulong revision = 1) => new()
    {
        CharId = id, HeroId = 1, Level = 1, OwnershipEpoch = 1, SaveRevision = revision,
        HasVitals = true, Hp = 20, Mp = 10
    };

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void WrongZoneRecordPreventsStartupWithoutChangingEvidence()
    {
        Guid id;
        using (var journal = new ZoneRecoveryJournal(_root, 1))
            id = journal.Persist(RecoveryRecordKind.Orphan, State(11), Guid.Empty, false).Id;
        string source = Path.Combine(ZoneRecoveryJournal.DirectoryFor(_root, 1), id.ToString("N") + ".hold");
        string targetDir = ZoneRecoveryJournal.DirectoryFor(_root, 2);
        Directory.CreateDirectory(targetDir);
        string target = Path.Combine(targetDir, Path.GetFileName(source));
        File.Copy(source, target);
        Assert.Throws<InvalidDataException>(() => new ZoneRecoveryJournal(_root, 2));
        Assert.Equal(File.ReadAllBytes(source), File.ReadAllBytes(target));
        using var reopened = new ZoneRecoveryJournal(_root, 1);
        Assert.Single(reopened.Pending);
    }

    [Fact]
    public void ArchiveCollisionDoesNotDiscardPendingEvidence()
    {
        using var journal = new ZoneRecoveryJournal(_root, 1);
        var record = journal.Persist(RecoveryRecordKind.VersionedFinal, State(11), Guid.Empty, false);
        string dir = ZoneRecoveryJournal.DirectoryFor(_root, 1);
        string archive = Path.Combine(dir, record.Id.ToString("N") + ".resolved");
        byte[] sentinel = { 1, 2, 3 };
        File.WriteAllBytes(archive, sentinel);
        Assert.ThrowsAny<IOException>(() => journal.Resolve(record.Key));
        Assert.Single(journal.Pending);
        Assert.Equal(sentinel, File.ReadAllBytes(archive));
        Assert.True(File.Exists(Path.Combine(dir, record.Id.ToString("N") + ".hold")));
    }

    [Fact]
    public void DifferentRevisionsStayIndependentAcrossRepeatedOpen()
    {
        RecoveryRecordKey first, second;
        using (var journal = new ZoneRecoveryJournal(_root, 1))
        {
            first = journal.Persist(RecoveryRecordKind.Orphan, State(11), Guid.Empty, false).Key;
            second = journal.Persist(RecoveryRecordKind.Orphan, State(11, 2), Guid.Empty, false).Key;
        }
        using (var journal = new ZoneRecoveryJournal(_root, 1))
        {
            Assert.Equal(2, journal.Pending.Count);
            Assert.True(journal.Resolve(first));
        }
        using var reopened = new ZoneRecoveryJournal(_root, 1);
        Assert.Equal(second, Assert.Single(reopened.Pending).Key);
    }

    [Fact]
    public void BurstRecoveryRecordsAreReopenedAndPartiallyArchivedExactly()
    {
        const int count = 128;
        var keys = new List<RecoveryRecordKey>();
        using (var journal = new ZoneRecoveryJournal(_root, 1))
            for (ulong id = 1; id <= count; id++)
                keys.Add(journal.Persist(RecoveryRecordKind.VersionedFinal, State(id), Guid.Empty, false).Key);
        using (var journal = new ZoneRecoveryJournal(_root, 1))
        {
            Assert.Equal(count, journal.Pending.Count);
            for (int i = 0; i < count; i += 2)
                Assert.True(journal.Resolve(keys[i]));
        }
        using var reopened = new ZoneRecoveryJournal(_root, 1);
        Assert.Equal(count / 2, reopened.Pending.Count);
        Assert.True(keys.Where((_, i) => i % 2 == 1).ToHashSet().SetEquals(reopened.Pending.Select(r => r.Key)));
        Assert.Equal(count / 2, Directory.GetFiles(ZoneRecoveryJournal.DirectoryFor(_root, 1), "*.resolved").Length);
    }
}
