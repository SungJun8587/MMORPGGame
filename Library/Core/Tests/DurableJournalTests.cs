using Core.Util;
using Xunit;

public class DurableJournalTests
{
    [Fact]
    public void SmallerLimitCannotDiscardAcknowledgementReserve()
    {
        string path = Path.GetTempFileName();
        try
        {
            using (var journal = new DurableOperationJournal(path))
            {
                journal.Enqueue(Guid.NewGuid(), new byte[DurableOperationJournal.MaxPayloadBytes]);
                journal.Enqueue(Guid.NewGuid(), new byte[1]);
            }
            Assert.Throws<InvalidDataException>(() => new DurableOperationJournal(path, DurableOperationJournal.MaxPayloadBytes + 128L));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task ResetOnlyWhenDrained()
    {
        string path = Path.GetTempFileName();
        Guid id = Guid.NewGuid();
        try
        {
            using (var journal = new DurableOperationJournal(path))
            {
                journal.Enqueue(id, new byte[] { 1 });
                Assert.False(journal.TryResetDrained());
                await journal.ReplayOneAsync((_, _, _) => Task.CompletedTask);
                Assert.True(journal.TryResetDrained());
            }
            Assert.Equal(0L, new FileInfo(path).Length);
            using var reopened = new DurableOperationJournal(path);
            Assert.Equal(0, reopened.PendingCount);
            reopened.Enqueue(id, new byte[] { 1 }); // downstream ledger must deduplicate
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task FailedHandlerRemainsPendingAcrossReopen()
    {
        string path = Path.GetTempFileName();
        Guid id = Guid.NewGuid();
        try
        {
            using (var journal = new DurableOperationJournal(path))
            {
                journal.Enqueue(id, new byte[] { 1, 2 });
                await Assert.ThrowsAsync<IOException>(() => journal.ReplayOneAsync((_, _, _) => throw new IOException()));
                Assert.Equal(1, journal.PendingCount);
            }
            using (var journal = new DurableOperationJournal(path))
            {
                Assert.True(await journal.ReplayOneAsync((key, data, _) => { Assert.Equal(id, key); Assert.Equal(new byte[] { 1, 2 }, data.ToArray()); return Task.CompletedTask; }));
            }
            using var reopened = new DurableOperationJournal(path);
            Assert.Equal(0, reopened.PendingCount);
            Assert.Throws<InvalidOperationException>(() => reopened.Enqueue(id, new byte[] { 1 }));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void IncompleteTailIsRemoved()
    {
        string path = Path.GetTempFileName();
        try
        {
            using (var journal = new DurableOperationJournal(path)) journal.Enqueue(Guid.NewGuid(), new byte[] { 7 });
            long length = new FileInfo(path).Length;
            using (var stream = new FileStream(path, FileMode.Append)) stream.Write(new byte[] { 17, 0 });
            using (var journal = new DurableOperationJournal(path)) Assert.Equal(1, journal.PendingCount);
            Assert.Equal(length, new FileInfo(path).Length);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void CorruptCompleteFrameFailsClosed()
    {
        string path = Path.GetTempFileName();
        try
        {
            using (var journal = new DurableOperationJournal(path)) journal.Enqueue(Guid.NewGuid(), new byte[] { 7 });
            using (var stream = new FileStream(path, FileMode.Open)) { stream.Position = 21; stream.WriteByte(8); }
            Assert.Throws<InvalidDataException>(() => new DurableOperationJournal(path));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task CompactionReclaimsCompletedSpaceAndKeepsPendingOrder()
    {
        string path = Path.GetTempFileName();
        Guid done = Guid.NewGuid(), first = Guid.NewGuid(), second = Guid.NewGuid();
        long max = DurableOperationJournal.MaxPayloadBytes + 4096L;
        try
        {
            using (var journal = new DurableOperationJournal(path, max))
            {
                journal.Enqueue(done, new byte[DurableOperationJournal.MaxPayloadBytes]);
                await journal.ReplayOneAsync((_, _, _) => Task.CompletedTask);
                journal.Enqueue(first, new byte[] { 1 });
                journal.Enqueue(second, new byte[8192]);        // 압축해야 들어간다
                Assert.True(new FileInfo(path).Length < 16384);
                Assert.False(File.Exists(path + ".compact"));
                Assert.Equal(2, journal.PendingCount);
                Assert.Throws<InvalidOperationException>(() => journal.Enqueue(first, new byte[] { 1 }));
                Assert.Throws<IOException>(() => new DurableOperationJournal(path, max));       // 압축 뒤에도 단일 소유
            }
            using var reopened = new DurableOperationJournal(path, max);
            var order = new List<Guid>();
            while (await reopened.ReplayOneAsync((id, _, _) => { order.Add(id); return Task.CompletedTask; })) { }
            Assert.Equal(new[] { first, second }, order.ToArray());
        }
        finally { File.Delete(path); File.Delete(path + ".lock"); }
    }

    [Fact]
    public void FullOfPendingEntriesStillRejects()
    {
        string path = Path.GetTempFileName();
        long max = DurableOperationJournal.MaxPayloadBytes + 4096L;
        try
        {
            File.WriteAllBytes(path + ".compact", new byte[] { 1, 2, 3 });       // 중단된 압축의 잔재
            using var journal = new DurableOperationJournal(path, max);
            Assert.False(File.Exists(path + ".compact"));
            journal.Enqueue(Guid.NewGuid(), new byte[DurableOperationJournal.MaxPayloadBytes]);
            long length = new FileInfo(path).Length;
            Assert.Throws<IOException>(() => journal.Enqueue(Guid.NewGuid(), new byte[8192]));
            Assert.Equal(1, journal.PendingCount);
            journal.Enqueue(Guid.NewGuid(), new byte[1]);       // 거절은 저널을 고장 상태로 만들지 않는다
            Assert.True(new FileInfo(path).Length > length);
        }
        finally { File.Delete(path); File.Delete(path + ".lock"); }
    }
}
