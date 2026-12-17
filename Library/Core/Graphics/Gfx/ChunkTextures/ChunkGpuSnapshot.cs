namespace Core.Gfx.ChunkTextures;

public readonly record struct ChunkGpuSnapshot(long Hits, long Misses, long CpuMisses,
    long BudgetRejections, long Uploads, long UploadedBytes, double RentMilliseconds,
    long RentFailures, long ResidentEvictions, long RevisionChanges, long Invalidations,
    long DeferredRequests, int Residents, int ProtectedCount, long ProtectedBytes, int PendingInvalidations)
{
    public double HitRate => Hits + Misses == 0 ? 0 : (double)Hits / (Hits + Misses);
}

public readonly record struct ChunkTextureUploadSnapshot(long Calls, long Failures,
    long UploadedBytes, double UploadMilliseconds, long Created, long Reused)
{
    public double ReuseRate => Created + Reused == 0 ? 0 : (double)Reused / (Created + Reused);
    public double MiBPerSecond => UploadMilliseconds <= 0 ? 0 : UploadedBytes / 1048576.0 * 1000 / UploadMilliseconds;
}
