using System.Buffers.Binary;
using System.Security.Cryptography;
using Core.Util;
using Xunit;

namespace Core.Tests;

public sealed class WriteBehindMemoryTests
{
    [Fact]
    public void SnapshotFactoryRunsOnlyForAcceptedNonStaleUpdates()
    {
        int copies = 0;
        int saved = 0;
        using var worker = new WriteBehindWorker<int, int>("snapshot",
            (batch, _) => saved = batch[0].Value, (_, value, _) => saved = value,
            flushIntervalMs: 60000, maxPending: 1, compareVersion: (a, b) => a.CompareTo(b));
        int Copy(int value) { ++copies; return value; }

        Assert.True(worker.EnqueueSnapshot(1, 5, Copy));
        Assert.True(worker.EnqueueSnapshot(1, 4, Copy)); // superseded
        Assert.False(worker.EnqueueSnapshot(2, 6, Copy)); // full
        Assert.Equal(1, copies);
        Assert.Equal(1L, worker.Rejected);
        Assert.True(worker.EnqueueSnapshot(1, 7, Copy));
        Assert.Equal(2, copies);
        Assert.True(worker.FlushWithoutLoss(5000));
        Assert.Equal(7, saved);
        Assert.True(worker.EnqueueSnapshot(2, 8, Copy));
        Assert.Equal(3, copies);
    }

    [Fact]
    public void DiscardThenRequeuePreservesFifoAndLatestValues()
    {
        var queue = new WriteBehindQueue<int, object>();
        object oldValue = new(), newValue = new(), otherValue = new();
        Assert.True(queue.Enqueue(1, oldValue, 0));
        Assert.True(queue.Enqueue(2, otherValue, 1));
        Assert.True(queue.Discard(1));
        Assert.True(queue.Enqueue(1, newValue, 2));

        var result = new List<KeyValuePair<int, object>>();
        Assert.Equal(2, queue.DrainAll(result));
        Assert.Equal(new[] { 2, 1 }, result.Select(x => x.Key).ToArray());
        Assert.Same(otherValue, result[0].Value);
        Assert.Same(newValue, result[1].Value);

        Assert.True(queue.Enqueue(3, oldValue, 3));
        Assert.True(queue.Discard(3)); // empty queue fast path
        Assert.True(queue.Enqueue(3, newValue, 4));
        result.Clear();
        Assert.Equal(1, queue.DrainAll(result));
        Assert.Same(newValue, result[0].Value);
    }

    // Independent legacy encoding: old implementation hashed kind + GUID + payload
    // as a single array and wrote that body with its length and checksum.
    private static byte[] LegacyFrame(byte kind, Guid id, byte[] payload)
    {
        byte[] body = new byte[17 + payload.Length];
        body[0] = kind;
        id.TryWriteBytes(body.AsSpan(1, 16));
        payload.CopyTo(body, 17);
        byte[] frame = new byte[4 + body.Length + 32];
        BinaryPrimitives.WriteInt32LittleEndian(frame, body.Length);
        body.CopyTo(frame, 4);
        SHA256.HashData(body).CopyTo(frame, 4 + body.Length);
        return frame;
    }

    [Theory]
    [InlineData(0)]
    [InlineData(8192)]
    [InlineData(DurableOperationJournal.MaxPayloadBytes)]
    public async Task JournalFramesAreByteCompatibleAndReplayIsolated(int length)
    {
        var dir = Directory.CreateTempSubdirectory("GS01CG-");
        string path = Path.Combine(dir.FullName, "save.journal");
        Guid id = Guid.NewGuid(), second = Guid.NewGuid();
        byte[] payload = new byte[length];
        new Random(123).NextBytes(payload);
        byte[] old = LegacyFrame(1, id, payload);
        byte[] next = { 9, 8, 7 };
        try
        {
            // Recovery of a file emitted by the old implementation.
            File.WriteAllBytes(path, old);
            using (var journal = new DurableOperationJournal(path))
            {
                Assert.Equal(1, journal.PendingCount);
                journal.Enqueue(second, next);
                next[0] = 0; // journal owns an independent copy
                await Assert.ThrowsAsync<IOException>(() => journal.ReplayOneAsync((key, memory, _) =>
                {
                    Assert.Equal(id, key);
                    Assert.Equal(payload, memory.ToArray());
                    if (memory.Length != 0 &&
                        System.Runtime.InteropServices.MemoryMarshal.TryGetArray(memory, out ArraySegment<byte> segment))
                        segment.Array![segment.Offset] ^= 0xFF;
                    throw new IOException("retry");
                }));
                Assert.Equal(2, journal.PendingCount);
                Assert.True(await journal.ReplayOneAsync((key, memory, _) =>
                {
                    Assert.Equal(id, key);
                    Assert.Equal(payload, memory.ToArray());
                    return Task.CompletedTask;
                }));
                Assert.True(await journal.ReplayOneAsync((key, memory, _) =>
                {
                    Assert.Equal(second, key);
                    Assert.Equal(new byte[] { 9, 8, 7 }, memory.ToArray());
                    return Task.CompletedTask;
                }));
            }
            byte[] expected = old.Concat(LegacyFrame(1, second, new byte[] { 9, 8, 7 }))
                .Concat(LegacyFrame(2, id, Array.Empty<byte>()))
                .Concat(LegacyFrame(2, second, Array.Empty<byte>())).ToArray();
            Assert.Equal(expected, File.ReadAllBytes(path));

            using var reopened = new DurableOperationJournal(path);
            Assert.Equal(0, reopened.PendingCount);
        }
        finally { dir.Delete(true); }
    }
}
