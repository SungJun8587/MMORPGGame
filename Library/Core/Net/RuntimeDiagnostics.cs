using System;
using System.Diagnostics;
using System.Threading;

namespace Core.Net;

public readonly record struct RuntimeSample(long TimestampMs, long CpuTicks, long AllocatedBytes,
    int Gen0, int Gen1, int Gen2, long CompletedWorkItems)
{
    public static RuntimeSample Capture(Process process, long now) => new(now,
        process.TotalProcessorTime.Ticks, GC.GetTotalAllocatedBytes(false),
        GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2),
        ThreadPool.CompletedWorkItemCount);
}

public readonly record struct RuntimeRates(double CpuPercent, double AllocationBytesPerSecond,
    int Gen0Delta, int Gen1Delta, int Gen2Delta, double CompletedWorkItemsPerSecond);

/// <summary>Single consumer; CPU percent normalized by available logical processors.</summary>
public sealed class RuntimeRateSampler
{
    private RuntimeSample? _previous;
    public bool TrySample(RuntimeSample current, int processors, out RuntimeRates rates)
    {
        if (processors <= 0) throw new ArgumentOutOfRangeException(nameof(processors));
        rates = default;
        var previous = _previous;
        if (previous is not RuntimeSample p) { _previous = current; return false; }
        if (current.TimestampMs == p.TimestampMs) return false;
        _previous = current;
        if (current.TimestampMs < p.TimestampMs || current.CpuTicks < p.CpuTicks ||
            current.AllocatedBytes < p.AllocatedBytes || current.Gen0 < p.Gen0 ||
            current.Gen1 < p.Gen1 || current.Gen2 < p.Gen2 || current.CompletedWorkItems < p.CompletedWorkItems)
            return false;
        double seconds = ((double)current.TimestampMs - p.TimestampMs) / 1000;
        rates = new((current.CpuTicks - p.CpuTicks) / (double)TimeSpan.TicksPerSecond / seconds / processors * 100,
            (current.AllocatedBytes - p.AllocatedBytes) / seconds,
            current.Gen0 - p.Gen0, current.Gen1 - p.Gen1, current.Gen2 - p.Gen2,
            (current.CompletedWorkItems - p.CompletedWorkItems) / seconds);
        return true;
    }
}

public readonly record struct RuntimeMemory(long WorkingSetBytes, long PrivateBytes, long ManagedBytes,
    long LastGcHeapBytes, long LastGcFragmentedBytes, long LastGcLohBytes, long LastGcIndex,
    int ProcessThreads, int Handles, int PoolThreads, long PendingWorkItems, int AvailableWorkers, int AvailableIo)
{
    public static RuntimeMemory Capture(Process process)
    {
        var gc = GC.GetGCMemoryInfo();
        var generations = gc.GenerationInfo;
        ThreadPool.GetAvailableThreads(out int workers, out int io);
        return new(process.WorkingSet64, process.PrivateMemorySize64, GC.GetTotalMemory(false),
            gc.HeapSizeBytes, gc.FragmentedBytes, generations.Length > 3 ? generations[3].SizeAfterBytes : -1,
            gc.Index, process.Threads.Count, process.HandleCount, ThreadPool.ThreadCount,
            ThreadPool.PendingWorkItemCount, workers, io);
    }
}
