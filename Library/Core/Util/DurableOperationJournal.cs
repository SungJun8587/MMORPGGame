using System;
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
            File.Delete(CompactPath);       // 바꿔치기 전에 중단된 압축본. 본 파일이 항상 기준이다
            _stream = Open();
            Recover();
        }
        catch { _stream?.Dispose(); _owner.Dispose(); throw; }
    }

    private string CompactPath => _path + ".compact";

    private FileStream Open() => new FileStream(_path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    public int PendingCount { get { lock (_gate) return _pending.Count; } }

    private void Check()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_faulted) throw new IOException("Journal faulted; reopen before continuing.");
    }

    // Frame: 4-byte little-endian body length, kind, GUID, payload, SHA256(body).
    private void Recover()
    {
        if (_stream.Length > _maxBytes) throw new InvalidDataException("Journal exceeds configured limit.");
        using var reader = new BinaryReader(_stream, System.Text.Encoding.UTF8, true);
        while (_stream.Position < _stream.Length)
        {
            long start = _stream.Position;
            if (_stream.Length - start < 4) { Truncate(start); break; }
            int length = reader.ReadInt32();
            if (length < 17 || length > MaxPayloadBytes + 17)
            {
                // 파일 크기만 늘고 내용이 기록되지 못한 꼬리(전원 장애)는 0으로 채워진다. 확정된 프레임이 없으므로 잘라낸다.
                if (length == 0 && IsZeroFrom(start)) { Truncate(start); break; }
                throw new InvalidDataException("Invalid journal frame length.");
            }
            if (_stream.Length - _stream.Position < length + 32L) { Truncate(start); break; }
            byte[] body = reader.ReadBytes(length);
            byte[] digest = reader.ReadBytes(32);
            if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(body), digest)) throw new InvalidDataException("Journal checksum mismatch.");
            Guid id = new Guid(body.AsSpan(1, 16));
            if (id == Guid.Empty) throw new InvalidDataException("Invalid operation ID.");
            if (body[0] == 1 && _ids.Add(id)) _pending.Enqueue(new Entry(id, body.AsSpan(17).ToArray()));
            else if (body[0] == 2 && length == 17 && _pending.TryPeek(out var entry) && entry.Id == id) _pending.Dequeue();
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
        _stream.Flush(true);
    }

    private void Append(byte kind, Guid id, ReadOnlySpan<byte> payload)
    {
        try
        {
            WriteFrame(_stream, kind, id, payload);
            _stream.Flush(true);
        }
        catch { _faulted = true; throw; }
    }

    private static void WriteFrame(Stream stream, byte kind, Guid id, ReadOnlySpan<byte> payload)
    {
        byte[] body = new byte[17 + payload.Length];
        body[0] = kind;
        id.TryWriteBytes(body.AsSpan(1, 16));
        payload.CopyTo(body.AsSpan(17));
        byte[] digest = SHA256.HashData(body);
        using var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, true);
        writer.Write(body.Length);
        writer.Write(body);
        writer.Write(digest);
        writer.Flush();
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
            output.Flush(true);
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
    public bool TryResetDrained()
    {
        lock (_gate)
        {
            Check();
            if (_replaying || _pending.Count != 0) return false;
            try
            {
                Truncate(0);
                _ids.Clear();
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
