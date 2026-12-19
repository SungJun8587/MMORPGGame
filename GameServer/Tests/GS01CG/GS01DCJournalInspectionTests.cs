using System.Buffers.Binary;
using System.Security.Cryptography;
using Core.Util;
using Game.Persistence;
using Game.ZoneCommon;
using Xunit;

namespace Game.Persistence.Tests;

public sealed class GS01DCJournalInspectionTests
{
    private static byte[] Frame(byte kind, Guid id, byte[] payload)
    {
        byte[] frame = new byte[53 + payload.Length];
        BinaryPrimitives.WriteInt32LittleEndian(frame, 17 + payload.Length);
        frame[4] = kind;
        id.TryWriteBytes(frame.AsSpan(5, 16));
        payload.CopyTo(frame, 21);
        SHA256.HashData(frame.AsSpan(4, 17 + payload.Length), frame.AsSpan(21 + payload.Length, 32));
        return frame;
    }

    private static void Append(string path, byte[] data)
    {
        using var output = new FileStream(path, FileMode.Append);
        output.Write(data);
    }

    [Fact]
    public async Task ValidFifoAndCopyRemainUnchangedWithNoCreatedLock()
    {
        var dir = Directory.CreateTempSubdirectory("GS01DC-");
        try
        {
            string path = Path.Combine(dir.FullName, "main.journal"), copy = Path.Combine(dir.FullName, "copy.journal");
            Guid done = Guid.NewGuid(), pending = Guid.NewGuid();
            using (var journal = new DurableOperationJournal(path))
            {
                journal.Enqueue(done, new byte[] { 1 });
                journal.Enqueue(pending, new byte[] { 2, 3 });
                Assert.True(await journal.ReplayOneAsync((_, _, _) => Task.CompletedTask));
            }
            File.Copy(path, copy);
            byte[] before = File.ReadAllBytes(copy);
            using (var inspector = new DurableJournalInspection(copy))
            {
                Assert.Equal(JournalInspectionStatus.Clean, inspector.Status);
                Assert.True(inspector.IsCompleteAuthoritative);
                Assert.False(inspector.ExistingLockHeld);
                Assert.Equal(3, inspector.FrameCount);
                Assert.Equal(2, inspector.EnqueuedCount);
                Assert.Equal(1, inspector.AckedCount);
                Assert.Equal((long)before.Length, inspector.VerifiedBytes);
                Assert.Equal(Convert.ToHexString(SHA256.HashData(before)), inspector.FileSha256);
                var entry = Assert.Single(inspector.Pending);
                Assert.Equal(pending, entry.OperationId);
                Assert.Equal(new byte[] { 2, 3 }, inspector.ReadPendingPayload(entry));
                Assert.Throws<ArgumentException>(() => inspector.ReadPendingPayload(entry with { Offset = 0 }));
            }
            Assert.Equal(before, File.ReadAllBytes(copy));
            Assert.False(File.Exists(copy + ".lock"));
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void IncompleteTailIsReportedNotTruncated(bool zeroFilled)
    {
        var dir = Directory.CreateTempSubdirectory("GS01DC-");
        try
        {
            string path = Path.Combine(dir.FullName, "main.journal");
            Guid id = Guid.NewGuid();
            using (var journal = new DurableOperationJournal(path)) journal.Enqueue(id, new byte[] { 4 });
            long verified = new FileInfo(path).Length;
            byte[] tail = zeroFilled ? new byte[16] : new byte[] { 17, 0 };
            Append(path, tail);
            byte[] before = File.ReadAllBytes(path);
            using (var inspector = new DurableJournalInspection(path))
            {
                Assert.Equal(JournalInspectionStatus.IncompleteTail, inspector.Status);
                Assert.False(inspector.IsCompleteAuthoritative);
                Assert.Equal(verified, inspector.VerifiedBytes);
                Assert.Equal((long)tail.Length, inspector.UnverifiedBytes);
                Assert.Equal(id, Assert.Single(inspector.Pending).OperationId);
            }
            Assert.Equal(before, File.ReadAllBytes(path));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void ChecksumMismatchStopsAtFirstBadFrameAndDoesNotResync()
    {
        var dir = Directory.CreateTempSubdirectory("GS01DC-");
        try
        {
            string path = Path.Combine(dir.FullName, "main.journal");
            Guid first = Guid.NewGuid();
            byte[] good = Frame(1, first, new byte[] { 7 });
            byte[] bad = Frame(1, Guid.NewGuid(), new byte[] { 8 });
            bad[21] ^= 1;
            File.WriteAllBytes(path, good.Concat(bad).Concat(Frame(1, Guid.NewGuid(), new byte[] { 9 })).ToArray());
            byte[] before = File.ReadAllBytes(path);
            using (var inspector = new DurableJournalInspection(path))
            {
                Assert.Equal(JournalInspectionStatus.Corrupt, inspector.Status);
                Assert.Equal((long)good.Length, inspector.VerifiedBytes);
                Assert.Single(inspector.Pending);
                Assert.Equal(first, inspector.Pending[0].OperationId);
            }
            Assert.Equal(before, File.ReadAllBytes(path));
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OutOfOrderAckOrDuplicateIdFailsClosed(bool duplicate)
    {
        var dir = Directory.CreateTempSubdirectory("GS01DC-");
        try
        {
            string path = Path.Combine(dir.FullName, "main.journal");
            Guid first = Guid.NewGuid(), second = Guid.NewGuid();
            byte[] a = Frame(1, first, new byte[] { 1 });
            byte[] b = Frame(1, second, new byte[] { 2 });
            byte[] invalid = duplicate ? Frame(1, first, new byte[] { 3 }) : Frame(2, second, Array.Empty<byte>());
            File.WriteAllBytes(path, a.Concat(b).Concat(invalid).ToArray());
            using var inspector = new DurableJournalInspection(path);
            Assert.Equal(JournalInspectionStatus.Corrupt, inspector.Status);
            Assert.Equal(0, inspector.AckedCount);
            Assert.Equal(new[] { first, second }, inspector.Pending.Select(p => p.OperationId).ToArray());
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void ActiveWriterLockRefusesInspectionAndLoneCompactIsOnlyCandidate()
    {
        var dir = Directory.CreateTempSubdirectory("GS01DC-");
        try
        {
            string path = Path.Combine(dir.FullName, "main.journal");
            using (var writer = new DurableOperationJournal(path))
            {
                writer.Enqueue(Guid.NewGuid(), new byte[] { 1 });
                Assert.ThrowsAny<IOException>(() => new DurableJournalInspection(path));
            }
            File.Move(path, path + ".compact");
            byte[] before = File.ReadAllBytes(path + ".compact");
            using (var inspector = new DurableJournalInspection(path))
            {
                Assert.Equal(JournalInspectionSource.CompactionCandidate, inspector.Source);
                Assert.Equal(JournalInspectionStatus.Clean, inspector.Status);
                Assert.False(inspector.IsCompleteAuthoritative);
                Assert.False(inspector.MainExists);
                Assert.Single(inspector.Pending);
            }
            Assert.False(File.Exists(path));
            Assert.Equal(before, File.ReadAllBytes(path + ".compact"));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void FrameLimitAndMissingFileDoNotGiveFalseCleanResult()
    {
        var dir = Directory.CreateTempSubdirectory("GS01DC-");
        try
        {
            string path = Path.Combine(dir.FullName, "main.journal");
            using (var missing = new DurableJournalInspection(path))
            {
                Assert.Equal(JournalInspectionStatus.Missing, missing.Status);
                Assert.False(missing.IsCompleteAuthoritative);
            }
            Assert.False(File.Exists(path));
            Assert.False(File.Exists(path + ".lock"));
            using (var journal = new DurableOperationJournal(path))
            {
                journal.Enqueue(Guid.NewGuid(), new byte[] { 1 });
                journal.Enqueue(Guid.NewGuid(), new byte[] { 2 });
            }
            using var limited = new DurableJournalInspection(path, maxFrames: 1);
            Assert.Equal(JournalInspectionStatus.FrameLimitExceeded, limited.Status);
            Assert.Equal(1, limited.FrameCount);
            Assert.Single(limited.Pending);
            Assert.True(limited.UnverifiedBytes > 0);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void AckReserveAndFileLimitAreReported()
    {
        var dir = Directory.CreateTempSubdirectory("GS01DC-");
        try
        {
            string path = Path.Combine(dir.FullName, "main.journal");
            File.WriteAllBytes(path, Frame(1, Guid.NewGuid(), new byte[DurableOperationJournal.MaxPayloadBytes]));
            Append(path, Frame(1, Guid.NewGuid(), new byte[30]));
            long length = new FileInfo(path).Length;
            using (var inspector = new DurableJournalInspection(path, maxBytes: length + 5))
                Assert.Equal(JournalInspectionStatus.AckReserveExceeded, inspector.Status);
            using (var inspector = new DurableJournalInspection(path, maxBytes: length - 1))
            {
                Assert.Equal(JournalInspectionStatus.FileLimitExceeded, inspector.Status);
                Assert.Null(inspector.FileSha256);
                Assert.Empty(inspector.Pending);
            }
            Assert.Equal(length, new FileInfo(path).Length);
        }
        finally { dir.Delete(true); }
    }
}
