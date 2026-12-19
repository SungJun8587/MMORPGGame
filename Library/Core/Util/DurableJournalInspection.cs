using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Threading;

namespace Core.Util;

public enum JournalInspectionStatus
{
    Clean, IncompleteTail, Corrupt, FileLimitExceeded, FrameLimitExceeded, AckReserveExceeded, Missing
}

public enum JournalInspectionSource { Main, CompactionCandidate, None }

public sealed record JournalPendingFrame(Guid OperationId, long Offset, int PayloadBytes);

/// <summary>A read-only forensic view. Pending frames are offsets into the still-locked
/// file, not copies of all player data. An invalid suffix makes the verified prefix
/// provisional; this API never truncates, compacts, creates a lock file, or writes ACKs.
/// Caller must stop the writer or use a consistent offline copy.</summary>
public sealed class DurableJournalInspection : IDisposable
{
    private const int Overhead = 53;
    private readonly FileStream? _owner;
    private readonly FileStream? _stream;
    private readonly Dictionary<Guid, JournalPendingFrame> _pendingById = new();
    private readonly IReadOnlyList<JournalPendingFrame> _pending;
    private bool _disposed;

    public string MainPath { get; }
    public string? InspectedPath { get; }
    public JournalInspectionSource Source { get; }
    public bool MainExists { get; }
    public bool CompactionExists { get; }
    public bool ExistingLockHeld => _owner != null;
    public long FileBytes { get; private set; }
    public string? FileSha256 { get; private set; }
    public long VerifiedBytes { get; private set; }
    public long UnverifiedBytes => FileBytes - VerifiedBytes;
    public long MaxBytes { get; }
    public int MaxFrames { get; }
    public int FrameCount { get; private set; }
    public int EnqueuedCount { get; private set; }
    public int AckedCount { get; private set; }
    public JournalInspectionStatus Status { get; private set; }
    public string Detail { get; private set; } = "";
    public IReadOnlyList<JournalPendingFrame> Pending => _pending;
    public bool IsCompleteAuthoritative => Source == JournalInspectionSource.Main && Status == JournalInspectionStatus.Clean;

    public DurableJournalInspection(string path, long maxBytes = 64L * 1024 * 1024, int maxFrames = 500_000,
        CancellationToken ct = default)
    {
        if (maxBytes < DurableOperationJournal.MaxPayloadBytes + 128L || maxBytes > 1024L * 1024 * 1024)
            throw new ArgumentOutOfRangeException(nameof(maxBytes));
        if (maxFrames < 1 || maxFrames > 1_000_000) throw new ArgumentOutOfRangeException(nameof(maxFrames));
        MaxBytes = maxBytes;
        MaxFrames = maxFrames;

        string fullPath = Path.GetFullPath(path);
        if (File.Exists(fullPath)) fullPath = File.ResolveLinkTarget(fullPath, true)?.FullName ?? fullPath;
        MainPath = fullPath;
        // Mirror the runtime's lock path, but do not create a lock on a copied journal.
        // If a lock is present, exclusive access fails while an owner is running.
        try { _owner = new FileStream(fullPath + ".lock", FileMode.Open, FileAccess.Read, FileShare.None); }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        try
        {
            MainExists = File.Exists(fullPath);
            CompactionExists = File.Exists(fullPath + ".compact");
            Source = MainExists ? JournalInspectionSource.Main : CompactionExists
                ? JournalInspectionSource.CompactionCandidate : JournalInspectionSource.None;
            InspectedPath = Source == JournalInspectionSource.Main ? fullPath :
                Source == JournalInspectionSource.CompactionCandidate ? fullPath + ".compact" : null;
            var queue = new Queue<JournalPendingFrame>();
            if (InspectedPath == null)
                SetStatus(JournalInspectionStatus.Missing, "Main and compaction files were not found.");
            else
            {
                _stream = new FileStream(InspectedPath, FileMode.Open, FileAccess.Read, FileShare.None);
                Scan(_stream, queue, ct);
            }
            var list = queue.ToArray();
            _pending = Array.AsReadOnly(list);
            foreach (var entry in list) _pendingById.Add(entry.OperationId, entry);
        }
        catch
        {
            _stream?.Dispose();
            _owner?.Dispose();
            throw;
        }
    }

    private void SetStatus(JournalInspectionStatus status, string detail)
    {
        Status = status;
        Detail = detail;
    }

    private static string HashFile(FileStream stream, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] chunk = new byte[64 * 1024];
        int read;
        stream.Position = 0;
        while ((read = stream.Read(chunk)) != 0)
        {
            ct.ThrowIfCancellationRequested();
            hash.AppendData(chunk.AsSpan(0, read));
        }
        stream.Position = 0;
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private void Scan(FileStream stream, Queue<JournalPendingFrame> queue, CancellationToken ct)
    {
        FileBytes = stream.Length;
        if (FileBytes > MaxBytes)
        {
            SetStatus(JournalInspectionStatus.FileLimitExceeded, "File exceeds configured journal limit; no frames inspected.");
            return;
        }
        FileSha256 = HashFile(stream, ct);
        var seen = new HashSet<Guid>();
        Span<byte> prefix = stackalloc byte[4];
        Span<byte> header = stackalloc byte[17];
        Span<byte> digest = stackalloc byte[32];
        Span<byte> expected = stackalloc byte[32];

        while (stream.Position < FileBytes)
        {
            ct.ThrowIfCancellationRequested();
            long start = stream.Position;
            if (FrameCount >= MaxFrames)
            {
                SetStatus(JournalInspectionStatus.FrameLimitExceeded, "Frame limit reached; remaining bytes were not interpreted.");
                return;
            }
            if (FileBytes - start < 4)
            {
                SetStatus(JournalInspectionStatus.IncompleteTail, "Incomplete length prefix; no bytes removed.");
                return;
            }
            stream.ReadExactly(prefix);
            int length = BinaryPrimitives.ReadInt32LittleEndian(prefix);
            if (length < 17 || length > DurableOperationJournal.MaxPayloadBytes + 17)
            {
                if (length == 0 && IsZeroFrom(stream, start, ct))
                    SetStatus(JournalInspectionStatus.IncompleteTail, "Zero-filled tail; no bytes removed.");
                else SetStatus(JournalInspectionStatus.Corrupt, "Invalid frame length; no resynchronization attempted.");
                return;
            }
            if (FileBytes - stream.Position < length + 32L)
            {
                SetStatus(JournalInspectionStatus.IncompleteTail, "Incomplete frame body or digest; no bytes removed.");
                return;
            }

            stream.ReadExactly(header);
            int payloadLength = length - header.Length;
            byte[] payload = payloadLength == 0 ? Array.Empty<byte>() : new byte[payloadLength];
            stream.ReadExactly(payload);
            stream.ReadExactly(digest);
            DurableOperationJournal.ComputeDigest(header, payload, expected);
            if (!CryptographicOperations.FixedTimeEquals(expected, digest))
            {
                SetStatus(JournalInspectionStatus.Corrupt, "Frame SHA-256 mismatch.");
                return;
            }

            Guid id = new Guid(header.Slice(1, 16));
            if (id == Guid.Empty)
            {
                SetStatus(JournalInspectionStatus.Corrupt, "Empty operation ID.");
                return;
            }
            if (header[0] == 1 && seen.Add(id))
            {
                queue.Enqueue(new JournalPendingFrame(id, start, payloadLength));
                EnqueuedCount++;
            }
            else if (header[0] == 2 && payloadLength == 0 && queue.TryPeek(out var head) && head.OperationId == id)
            {
                queue.Dequeue();
                AckedCount++;
            }
            else
            {
                SetStatus(JournalInspectionStatus.Corrupt, "Duplicate enqueue, invalid frame kind, or non-FIFO ACK.");
                return;
            }
            FrameCount++;
            VerifiedBytes = stream.Position;
        }

        if (VerifiedBytes + queue.Count * (long)Overhead > MaxBytes)
            SetStatus(JournalInspectionStatus.AckReserveExceeded, "Insufficient space reserved for pending ACK frames.");
        else SetStatus(JournalInspectionStatus.Clean, "All frames and FIFO sequence verified.");
    }

    private static bool IsZeroFrom(FileStream stream, long start, CancellationToken ct)
    {
        stream.Position = start;
        Span<byte> chunk = stackalloc byte[4096];
        int count;
        while ((count = stream.Read(chunk)) != 0)
        {
            ct.ThrowIfCancellationRequested();
            if (chunk.Slice(0, count).IndexOfAnyExcept((byte)0) >= 0) return false;
        }
        return true;
    }

    /// <summary>Read one verified pending frame while holding the file open, checking
    /// identity and digest again. Caller must not share the session across threads.</summary>
    public byte[] ReadPendingPayload(JournalPendingFrame frame)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_pendingById.TryGetValue(frame.OperationId, out JournalPendingFrame? known) || known != frame)
            throw new ArgumentException("Frame is not pending in this inspection.", nameof(frame));
        FileStream stream = _stream ?? throw new InvalidOperationException("No source file.");
        if (stream.Length != FileBytes) throw new IOException("Journal changed during inspection.");
        stream.Position = frame.Offset;
        Span<byte> prefix = stackalloc byte[4];
        Span<byte> header = stackalloc byte[17];
        Span<byte> digest = stackalloc byte[32];
        Span<byte> expected = stackalloc byte[32];
        stream.ReadExactly(prefix);
        if (BinaryPrimitives.ReadInt32LittleEndian(prefix) != checked(17 + frame.PayloadBytes))
            throw new InvalidDataException("Inspected frame length changed.");
        stream.ReadExactly(header);
        if (header[0] != 1 || new Guid(header.Slice(1)) != frame.OperationId)
            throw new InvalidDataException("Inspected operation changed.");
        byte[] payload = new byte[frame.PayloadBytes];
        stream.ReadExactly(payload);
        stream.ReadExactly(digest);
        DurableOperationJournal.ComputeDigest(header, payload, expected);
        if (!CryptographicOperations.FixedTimeEquals(expected, digest))
            throw new InvalidDataException("Inspected frame digest changed.");
        return payload;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _stream?.Dispose(); }
        finally { _owner?.Dispose(); }
    }
}
