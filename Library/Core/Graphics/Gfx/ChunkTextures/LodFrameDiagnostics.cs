using System.Collections.Generic;
using Core.Graphics.Chunked;

namespace Core.Gfx.ChunkTextures;

public readonly record struct LodFrameDiagnostics(long Frame, int DesiredLevel, int Visible,
    int Drawn, int CoarserFallbacks, int PlannedPromotions, int Requests, int Checks,
    int ReservedAttempts, long ReservedBytes, double UploadPhaseMilliseconds,
    IReadOnlyList<int> DisplayDistribution, int WaitingForTarget, int ReachedTarget,
    long TargetDelayFramesSum, long TotalDrawn, long TotalPlannedPromotions)
{
    public double Coverage => Visible == 0 ? 1 : (double)Drawn / Visible;
    public double MeanReachedDelayFrames => ReachedTarget == 0 ? 0 : (double)TargetDelayFramesSum / ReachedTarget;
}

public sealed record LodLevelDiagnostics(int Level, ChunkCacheDiagnostics Cpu,
    ChunkGpuSnapshot Gpu, (ChunkKey Key, int UploadedRows, int TotalRows)? Partial);
public sealed record LodMemoryDiagnostics(IReadOnlyList<LodLevelDiagnostics> Levels,
    ChunkTextureMemorySnapshot Pool, ChunkTextureUploadSnapshot Upload);
