namespace Core.Graphics.Chunked;

/// <summary>Process-wide statistics for ChunkBuffer instances in this assembly.
/// Counts rented array capacity, not CLR heap size or arrays retained by ArrayPool.
/// Reference count is an independently sampled diagnostic.</summary>
public static class ChunkMemoryTracker
{
    private static readonly object Gate = new();
    private static long _activeBuffers, _rentedBytes, _logicalBytes;
    private static long _peakRentedBytes, _rentCount, _returnCount;
    private static long _activeReferences;

    internal static void OnRent(int rented, int logical)
    {
        lock (Gate)
        {
            _activeBuffers++;
            _rentedBytes += rented;
            _logicalBytes += logical;
            _peakRentedBytes = Math.Max(_peakRentedBytes, _rentedBytes);
            if (_rentCount < long.MaxValue) _rentCount++;
            Interlocked.Increment(ref _activeReferences);
        }
    }

    internal static void OnAddReference() =>
        Interlocked.Increment(ref _activeReferences);

    internal static void OnReleaseReference() =>
        Interlocked.Decrement(ref _activeReferences);

    internal static void OnReturn(int rented, int logical)
    {
        lock (Gate)
        {
            _activeBuffers--;
            _rentedBytes -= rented;
            _logicalBytes -= logical;
            if (_returnCount < long.MaxValue) _returnCount++;
        }
    }

    public static ChunkMemorySnapshot GetSnapshot()
    {
        lock (Gate)
            return new(_activeBuffers, _rentedBytes, _logicalBytes,
                _peakRentedBytes, _rentCount, _returnCount,
                Interlocked.Read(ref _activeReferences));
    }
}

public readonly record struct ChunkMemorySnapshot(
    long ActiveBuffers,
    long ActiveRentedBytes,
    long ActiveLogicalBytes,
    long PeakRentedBytes,
    long RentCount,
    long ReturnCount,
    long ActiveReferences)
{
    public long ArrayCapacityOverheadBytes =>
        ActiveRentedBytes - ActiveLogicalBytes;
}
