namespace Core.Graphics.Chunked;

/// <summary>Lifetime counters for one cache. Admissions include replacements,
/// but exclude duplicate submissions. Invalidations count explicit Remove only.</summary>
public readonly record struct ChunkCacheDiagnostics(
    long BudgetBytes, long RentedBytes, long LogicalBytes, long PeakRentedBytes,
    int Count, bool IsDisposed, long Hits, long Misses, long Admissions,
    long Rejections, long Replacements, long DuplicateAdmissions,
    long Invalidations, long OversizedRejections, long DisposedRejections,
    int VisibleKeys, int ResidentProtected, long ProtectedBytes,
    long ProtectionRejections, long BudgetEvictions)
{
    public long AvailableBytes => BudgetBytes - RentedBytes;
    public double HitRate => Hits == 0 && Misses == 0
        ? 0 : Hits / ((double)Hits + Misses);
    public double Utilization => BudgetBytes == 0 ? 0 : (double)RentedBytes / BudgetBytes;
}

/// <summary>Cache and assembly-wide buffer statistics sampled separately.
/// No atomic cross-cache/global consistency is promised.</summary>
public readonly record struct ChunkDiagnosticsSnapshot(
    ChunkCacheDiagnostics Cache, ChunkMemorySnapshot Global)
{
    public static ChunkDiagnosticsSnapshot Capture(ChunkCache cache)
    {
        ArgumentNullException.ThrowIfNull(cache);
        return new(cache.GetDiagnostics(), ChunkMemoryTracker.GetSnapshot());
    }
}
