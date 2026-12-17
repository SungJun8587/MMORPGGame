namespace Core.Gfx.ChunkTextures;

public readonly record struct ChunkTextureMemorySnapshot(
    long BudgetBytes, long ActiveBytes, long IdleBytes, long QuarantineBytes,
    long PeakBytes, int ActiveCount, int IdleCount, int QuarantineCount,
    long Created, long Deleted, long Reused, long BudgetRejections, long IdleEvictions)
{
    public long TotalBytes => ActiveBytes + IdleBytes + QuarantineBytes;
    public long AvailableBytes => BudgetBytes - TotalBytes;
}
