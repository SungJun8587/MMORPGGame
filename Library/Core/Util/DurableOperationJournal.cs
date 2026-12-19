using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace Core.Util;

/// <summary>
/// Single-owner durable FIFO outbox. The handler must deduplicate effects using the operation ID.
/// <para>When an Enqueue does not fit and at least an eighth of the capacity belongs to completed operations, the file is compacted
/// to the pending entries (written to "path.compact", then atomically renamed over path). Compaction forgets completed IDs.
/// Ownership is held through "path.lock", which stays on disk.</para>
/// </summary>
public sealed class DurableOperationJournal : IDisposable
{
    public const int MaxPayloadBytes = 1024 * 1024;
    private readonly object _gate = new();
    private readonly string _path;
    private readonly FileStream _owner;     // 압축이 본 파일을 닫고 바꿔치기하는 동안에도 소유권을 유지한다
    private FileStream _stream;
    private readonly Queue<Entry> _pending = new();
    private readonly HashSet<Guid> _ids = new();
    private readonly long _maxBytes;
    private bool _disposed, _faulted, _replaying;
    private long _durableFlushes, _drainedResets;
    /// <summary>Successful Flush(true) calls in this instance, including maintenance.</summary>
    public long DurableFlushes => Interlocked.Read(ref _durableFlushes);
    public long DrainedResets => Interlocked.Read(ref _drainedResets);
    private sealed record Entry(Guid Id, byte[] Payload);

    public DurableOperationJournal(string path, long maxBytes = 64 * 1024 * 1024)
    {
        if (maxBytes < MaxPayloadBytes + 128 || maxBytes > 1024L * 1024 * 1024) throw new ArgumentOutOfRangeException(nameof(maxBytes));
        _maxBytes = maxBytes;
        _path = Path.GetFullPath(path);
        // 심볼릭 링크면 대상 파일을 바꿔치기해야 링크가 유지된다.
        if (File.Exists(_path)) _path = File.ResolveLinkTarget(_path, true)?.FullName ?? _path;
        _owner = new FileStream(_path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            // A lone compaction file may be the only recoverable copy. Never
            // discard it and create an empty journal if the authoritative file is missing.
            if (File.Exists(CompactPath) && !File.Exists(_path))
                throw new InvalidDataException("Journal main file is missing while a compaction file exists; preserve both for offline recovery.");
            File.Delete(CompactPath);       // 바꿔치기 전에 중단된 압축본. 본 파일이 항상 기준이다
            _stream = Open();
            Recover();
        }
        catch { _stream?.Dispose(); _owner.Dispose(); throw; }
    }

    private string CompactPath => _path + ".compact";

    private FileStream Open() => new FileStream(_path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    public int PendingCount { get { lock (_gate) return _pending.Count; } }
    // Recovery diagnostics only; a truncated tail was not a complete verified frame.
    public long RecoveredTailBytes { get; private set; }

    private void TruncateRecoveredTail(long position)
    {
        RecoveredTailBytes += _stream.Length - position;
        Truncate(position);
    }

    private void Check()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_faulted) throw new IOException("Journal faulted; reopen before continuing.");
    }

    // Frame: 4-byte little-endian body length, kind, GUID, payload, SHA256(body).
    private void Recover()
    {
        // Exclusive file ownership makes the scan length stable until we
        // deliberately truncate an incomplete tail (and then leave the loop).
        long scanLength = _stream.Length;
        if (scanLength > _maxBytes) throw new InvalidDataException("Journal exceeds configured limit.");
        using var recoveryHasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> lengthBytes = stackalloc byte[4];
        Span<byte> header = stackalloc byte[17];
        Span<byte> digest = stackalloc byte[32];
        Span<byte> computed = stackalloc byte[32];
        while (_stream.Position < scanLength)
        {
            long start = _stream.Position;
            if (scanLength - start < 4) { TruncateRecoveredTail(start); break; }
            _stream.ReadExactly(lengthBytes);
            int length = BinaryPrimitives.ReadInt32LittleEndian(lengthBytes);
            if (length < 17 || length > MaxPayloadBytes + 17)
            {
                // 파일 크기만 늘고 내용이 기록되지 못한 꼬리(전원 장애)는 0으로 채워진다. 확정된 프레임이 없으므로 잘라낸다.
                if (length == 0 && IsZeroFrom(start)) { TruncateRecoveredTail(start); break; }
                throw new InvalidDataException("Invalid journal frame length.");
            }
            if (scanLength - _stream.Position < length + 32L) { TruncateRecoveredTail(start); break; }
            _stream.ReadExactly(header);
            int payloadLength = length - header.Length;
            byte[] payload = payloadLength == 0 ? Array.Empty<byte>() : new byte[payloadLength];
            _stream.ReadExactly(payload);
            _stream.ReadExactly(digest);
            if (payloadLength == 0) SHA256.HashData(header, computed);
            else ComputePayloadDigest(recoveryHasher, header, payload, computed);
            if (!CryptographicOperations.FixedTimeEquals(computed, digest)) throw new InvalidDataException("Journal checksum mismatch.");
            Guid id = new Guid(header.Slice(1, 16));
            if (id == Guid.Empty) throw new InvalidDataException("Invalid operation ID.");
            // The exact-sized payload belongs to the journal; no second recovery copy.
            if (header[0] == 1 && _ids.Add(id)) _pending.Enqueue(new Entry(id, payload));
            else if (header[0] == 2 && length == 17 && _pending.TryPeek(out var entry) && entry.Id == id) _pending.Dequeue();
            else throw new InvalidDataException("Invalid journal operation sequence.");
        }
        if (_stream.Length + _pending.Count * 53L > _maxBytes)
            throw new InvalidDataException("Journal has insufficient reserved acknowledgement space.");
    }

    private bool IsZeroFrom(long position)
    {
        _stream.Position = position;
        Span<byte> chunk = stackalloc byte[4096];
        int read;
        while ((read = _stream.Read(chunk)) > 0)
            if (chunk.Slice(0, read).IndexOfAnyExcept((byte)0) >= 0) return false;
        return true;
    }

    private void Truncate(long position)
    {
        _stream.SetLength(position);
        _stream.Position = position;
        FlushDurably(_stream);
    }

    private void FlushDurably(FileStream stream)
    {
        stream.Flush(true);
        Interlocked.Increment(ref _durableFlushes);
    }

    private void Append(byte kind, Guid id, ReadOnlySpan<byte> payload)
    {
        try
        {
            WriteFrame(_stream, kind, id, payload);
            FlushDurably(_stream);
        }
        catch { _faulted = true; throw; }
    }

    private static void WriteFrame(Stream stream, byte kind, Guid id, ReadOnlySpan<byte> payload)
    {
        // Keep the exact legacy frame layout: length | kind + ID | payload | SHA256.
        // Hash and write segments directly rather than allocating a second payload-sized
        // body array. Only the small header and checksum live on the stack.
        Span<byte> prefix = stackalloc byte[21];
        BinaryPrimitives.WriteInt32LittleEndian(prefix, 17 + payload.Length);
        prefix[4] = kind;
        id.TryWriteBytes(prefix.Slice(5, 16));
        Span<byte> digest = stackalloc byte[32];
        ComputeDigest(prefix.Slice(4), payload, digest);
        stream.Write(prefix);
        stream.Write(payload);
        stream.Write(digest);
        // The caller flushes the complete frame (or replacement file) durably.
        // Do not force an extra buffered flush for each frame during compaction.
    }

    internal static void ComputeDigest(ReadOnlySpan<byte> header, ReadOnlySpan<byte> payload, Span<byte> digest)
    {
        if (payload.IsEmpty)
        {
            SHA256.HashData(header, digest);
            return;
        }
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        ComputePayloadDigest(hash, header, payload, digest);
    }

    private static void ComputePayloadDigest(IncrementalHash hash, ReadOnlySpan<byte> header,
        ReadOnlySpan<byte> payload, Span<byte> digest)
    {
        hash.AppendData(header);
        hash.AppendData(payload);
        if (!hash.TryGetHashAndReset(digest, out int written) || written != 32)
            throw new CryptographicException("Invalid journal digest length.");
    }

    // 새 항목과, 남은 모든 항목의 확인 기록 자리까지 들어가는지.
    private bool Fits(long usedBytes, int payloadLength)
        => usedBytes + payloadLength + 53L + (_pending.Count + 1L) * 53L <= _maxBytes;

    // 회수량이 적을 때는 압축하지 않는다. 거의 가득 찬 파일을 항목마다 다시 쓰게 되기 때문이다.
    private bool TryCompact(int payloadLength)
    {
        long live = 0;
        foreach (Entry entry in _pending) live += 53L + entry.Payload.Length;
        if (_stream.Length - live < _maxBytes / 8 || !Fits(live, payloadLength)) return false;

        try
        {
            using var output = new FileStream(CompactPath, FileMode.Create, FileAccess.Write, FileShare.None);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(CompactPath, File.GetUnixFileMode(_path));
            foreach (Entry entry in _pending) WriteFrame(output, 1, entry.Id, entry.Payload);
            FlushDurably(output);
        }
        catch
        {
            try { File.Delete(CompactPath); } catch (Exception) { }     // 본 파일은 그대로다
            throw;
        }

        try
        {
            _stream.Dispose();
            DurableFile.Replace(CompactPath, _path);
            _stream = Open();
            _stream.Position = _stream.Length;
            _ids.Clear();
            foreach (Entry entry in _pending) _ids.Add(entry.Id);
        }
        catch { _faulted = true; throw; }
        return true;
    }

    public void Enqueue(Guid id, ReadOnlySpan<byte> payload)
    {
        if (id == Guid.Empty || payload.Length > MaxPayloadBytes) throw new ArgumentException("Invalid operation.");
        lock (_gate)
        {
            Check();
            if (_ids.Contains(id)) throw new InvalidOperationException("Operation ID already recorded.");
            // Reserve space for every outstanding acknowledgement, including this one.
            if (!Fits(_stream.Length, payload.Length) && !TryCompact(payload.Length)) throw new IOException("Journal capacity exhausted.");
            var entry = new Entry(id, payload.ToArray());
            Append(1, id, entry.Payload);
            try { _ids.Add(id); _pending.Enqueue(entry); }
            catch { _faulted = true; throw; }
        }
    }

    /// <summary>Replays one entry. Failure or cancellation leaves it pending. Only one replay may run at a time.</summary>
    public async Task<bool> ReplayOneAsync(Func<Guid, ReadOnlyMemory<byte>, CancellationToken, Task> handler, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(handler);
        Entry entry;
        lock (_gate)
        {
            Check();
            ct.ThrowIfCancellationRequested();
            if (_replaying) throw new InvalidOperationException("Replay already running.");
            if (!_pending.TryPeek(out var next)) return false;
            entry = next;
            _replaying = true;
        }
        try
        {
            await handler(entry.Id, (byte[])entry.Payload.Clone(), ct).ConfigureAwait(false);
            lock (_gate)
            {
                Check();
                Append(2, entry.Id, Array.Empty<byte>());
                _pending.Dequeue();
            }
            return true;
        }
        finally { lock (_gate) _replaying = false; }
    }

    /// <summary>Reclaims a drained journal. Completed IDs are forgotten; durable downstream deduplication is required.</summary>
    public bool TryResetDrained() => TryResetDrained(0);

    /// <summary>Reset only a fully acknowledged file at or above the threshold.
    /// An already empty file needs no disk flush; zero preserves eager reclamation.</summary>
    public bool TryResetDrained(long minimumBytes)
    {
        if (minimumBytes < 0) throw new ArgumentOutOfRangeException(nameof(minimumBytes));
        lock (_gate)
        {
            Check();
            if (_replaying || _pending.Count != 0) return false;
            if (_stream.Length < minimumBytes) return false;
            if (_stream.Length == 0) return true;
            try
            {
                Truncate(0);
                _ids.Clear();
                Interlocked.Increment(ref _drainedResets);
                return true;
            }
            catch { _faulted = true; throw; }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            if (_replaying) throw new InvalidOperationException("Wait for replay before disposing.");
            _disposed = true;
            _stream.Dispose();
            _owner.Dispose();
        }
    }
}
