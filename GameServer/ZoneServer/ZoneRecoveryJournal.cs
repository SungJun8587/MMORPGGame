using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using Game.Persistence;
using Game.ZoneCommon;

namespace Game.ZoneServer;

internal enum RecoveryRecordKind : byte { Orphan = 1, VersionedFinal = 2, OwnedFinal = 3, ShutdownCheckpoint = 4 }

internal readonly record struct RecoveryRecordKey(ulong Character, ulong Epoch, ulong Revision,
    Guid Transfer, bool Release, RecoveryRecordKind Kind);

internal sealed record ZoneRecoveryRecord(Guid Id, RecoveryRecordKind Kind, long CapturedUtcTicks,
    PlayerJournalRecord Payload, byte[] PayloadBytes)
{
    public RecoveryRecordKey Key => new(Payload.State.CharId, Payload.State.OwnershipEpoch,
        Payload.State.SaveRevision, Payload.TransferId, Payload.Release, Kind);
}

// A separate recovery evidence store. Never feed these files to the Gateway write-behind replay.
// Single writer; callers serialize on the zone thread, or hold this lock while offline.
internal sealed class ZoneRecoveryJournal : IDisposable
{
    private const int HeaderSize = 37;
    private const int HashSize = 32;
    private const int MaxPendingRecords = 8192;
    private static ReadOnlySpan<byte> Magic => "ZRH1"u8;
    private readonly FileStream _lock;
    private readonly uint _zoneId;
    private readonly string _directory;
    private readonly Dictionary<RecoveryRecordKey, ZoneRecoveryRecord> _pending = new();

    internal IReadOnlyCollection<ZoneRecoveryRecord> Pending => _pending.Values;
    internal static string DirectoryFor(string root, uint zoneId)
        => Path.Combine(Path.GetFullPath(root), "Zone-" + zoneId.ToString(System.Globalization.CultureInfo.InvariantCulture));

    internal ZoneRecoveryJournal(string root, uint zoneId)
    {
        if (string.IsNullOrWhiteSpace(root)) throw new ArgumentException("Invalid recovery directory/zone.");
        _zoneId = zoneId;
        _directory = DirectoryFor(root, zoneId);
        ScopedRecoveryPaths.VerifyNoAlias(_directory);
        Directory.CreateDirectory(_directory);
        ScopedRecoveryPaths.VerifyNoAlias(_directory);
        string lockPath = Path.Combine(_directory, "recovery.lock");
        if (File.Exists(lockPath) && (File.GetAttributes(lockPath) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Unsafe recovery lock path.");
        _lock = new FileStream(Path.Combine(_directory, "recovery.lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None);
        try
        {
            // A crash between creation and publication is ambiguous. Do not hide an incomplete write.
            foreach (string path in Directory.EnumerateFileSystemEntries(_directory))
            {
                if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                    throw new InvalidDataException("Unsafe recovery entry.");
                if (string.Equals(Path.GetFileName(path), "recovery.lock", StringComparison.OrdinalIgnoreCase)) continue;
                string extension = Path.GetExtension(path);
                if (string.Equals(extension, ".resolved", StringComparison.OrdinalIgnoreCase)) continue;
                if (!string.Equals(extension, ".hold", StringComparison.Ordinal))
                    throw new InvalidDataException("Unknown or incomplete recovery evidence; offline inspection required.");
                if (_pending.Count >= MaxPendingRecords) throw new InvalidDataException("Recovery record count exceeds limit.");
                ZoneRecoveryRecord record = Read(path, zoneId);
                if (!_pending.TryAdd(record.Key, record)) throw new InvalidDataException("Duplicate recovery identity.");
            }
        }
        catch { _lock.Dispose(); throw; }
    }

    internal ZoneRecoveryRecord Persist(RecoveryRecordKind kind, PlayerState state, Guid transfer, bool release)
    {
        ValidateKind(kind, state, transfer, release);
        byte[] payload = PlayerJournalRecord.Encode(state, transfer, release, requiresReceipt: true);
        var key = new RecoveryRecordKey(state.CharId, state.OwnershipEpoch, state.SaveRevision, transfer, release, kind);
        if (_pending.TryGetValue(key, out var existing))
        {
            if (!payload.AsSpan().SequenceEqual(existing.PayloadBytes))
                throw new InvalidDataException("Conflicting recovery payload for the same identity.");
            return existing;
        }
        if (_pending.Count >= MaxPendingRecords) throw new IOException("Recovery record count exceeds limit.");
        Guid id = Guid.NewGuid();
        long ticks = DateTime.UtcNow.Ticks;
        byte[] data = new byte[HeaderSize + payload.Length + HashSize];
        Magic.CopyTo(data);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4), _zoneId);
        data[8] = (byte)kind;
        BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(9), ticks);
        id.TryWriteBytes(data.AsSpan(17, 16));
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(33), payload.Length);
        payload.CopyTo(data, HeaderSize);
        SHA256.HashData(data.AsSpan(0, data.Length - HashSize)).CopyTo(data, data.Length - HashSize);
        string temp = FileFor(id, ".tmp");
        string target = FileFor(id, ".hold");
        using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            file.Write(data);
            file.Flush(flushToDisk: true);
        }
        File.Move(temp, target);
        var record = new ZoneRecoveryRecord(id, kind, ticks, PlayerJournalRecord.Decode(payload), payload);
        _pending.Add(key, record);
        return record;
    }

    // Caller must have independently verified a matching durable ACK or exact offline DB evidence.
    // Retain the evidence as a resolved file rather than deleting the only copy.
    internal bool Resolve(RecoveryRecordKey key)
    {
        if (!_pending.TryGetValue(key, out var record)) return false;
        File.Move(FileFor(record.Id, ".hold"), FileFor(record.Id, ".resolved"));
        _pending.Remove(key);
        return true;
    }

    private string FileFor(Guid id, string extension) => Path.Combine(_directory, id.ToString("N") + extension);

    private static ZoneRecoveryRecord Read(string path, uint zoneId)
    {
        int expected = HeaderSize + ZoneStateSave.PacketSize + 21 + HashSize;
        // Fixed-length reads prevent unbounded allocation on a corrupt file.
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length != expected) throw new InvalidDataException("Invalid recovery file length.");
        byte[] data = new byte[expected];
        file.ReadExactly(data);
        if (!data.AsSpan(0, 4).SequenceEqual(Magic) || BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(4)) != zoneId ||
            !CryptographicOperations.FixedTimeEquals(SHA256.HashData(data.AsSpan(0, data.Length - HashSize)), data.AsSpan(data.Length - HashSize)))
            throw new InvalidDataException("Invalid recovery file header/hash.");
        long ticks = BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(9));
        Guid id = new(data.AsSpan(17, 16));
        int length = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(33));
        if (ticks <= 0 || ticks > DateTime.MaxValue.Ticks || id == Guid.Empty ||
            !string.Equals(Path.GetFileNameWithoutExtension(path), id.ToString("N"), StringComparison.OrdinalIgnoreCase) ||
            length != expected - HeaderSize - HashSize)
            throw new InvalidDataException("Invalid recovery file metadata.");
        var kind = (RecoveryRecordKind)data[8];
        byte[] payload = data.AsSpan(HeaderSize, length).ToArray();
        var record = PlayerJournalRecord.Decode(payload);
        if (!record.RequiresReceipt) throw new InvalidDataException("Unexpected recovery payload format.");
        ValidateKind(kind, record.State, record.TransferId, record.Release);
        return new ZoneRecoveryRecord(id, kind, ticks, record, payload);
    }

    private static void ValidateKind(RecoveryRecordKind kind, PlayerState state, Guid transfer, bool release)
    {
        bool valid = kind switch
        {
            RecoveryRecordKind.Orphan => transfer == Guid.Empty && !release,
            RecoveryRecordKind.VersionedFinal => transfer == Guid.Empty && !release && state.OwnershipEpoch != 0 && !state.Interim,
            RecoveryRecordKind.OwnedFinal => transfer != Guid.Empty && release && !state.Interim,
            RecoveryRecordKind.ShutdownCheckpoint => !release && state.Interim,
            _ => false
        };
        if (!valid) throw new InvalidDataException("Invalid recovery record kind/payload.");
    }

    public void Dispose() => _lock.Dispose();
}
