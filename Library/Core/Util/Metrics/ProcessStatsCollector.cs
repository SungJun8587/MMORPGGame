// ProcessStatsCollector.cs : 현재 프로세스의 CPU/메모리/GC/스레드풀 수치를 MetricRegistry 에 채운다. 올리는 이름은 다음과 같다(머리말을 앞에 붙일 수 있다).
//   process_cpu_usage_ratio, process_working_set_bytes (Gauge), process_cpu_time_ms_total (Counter)
//   dotnet_gc_heap_bytes, dotnet_gc_committed_bytes (Gauge)
//   dotnet_gc_collections_gen0_total, dotnet_gc_collections_gen1_total, dotnet_gc_collections_gen2_total, dotnet_gc_pause_ms_total (Counter)
//   dotnet_threadpool_threads, dotnet_threadpool_queue_length (Gauge), dotnet_threadpool_completed_total (Counter)
using System;
using System.Diagnostics;
using System.Threading;

namespace Core.Util;

/// <summary>
/// 프로세스 상태를 읽어 지표에 넣는다. <see cref="Start"/>로 주기 수집을 켜거나, 지표를 내보내기 직전에 <see cref="Collect"/>를 직접 부른다.
/// 값을 넣기만 하고 판단이나 조치는 하지 않는다. 모든 멤버는 여러 스레드에서 불러도 된다.
/// 누적 카운터에 증가분을 더하므로, 같은 저장소와 머리말에는 하나만 만든다(여럿이면 누적값이 겹쳐 더해진다).
/// </summary>
public sealed class ProcessStatsCollector : IDisposable
{
    private const int MinIntervalMs = 100;

    private readonly object _sync = new object();
    private readonly Process _process = Process.GetCurrentProcess();

    private readonly Gauge _cpuUsage, _workingSet, _gcHeap, _gcCommitted, _poolThreads, _poolQueue;
    private readonly Counter _cpuTimeMs, _gen0, _gen1, _gen2, _gcPauseMs, _poolCompleted;

    // 직전 수집의 누적값(증가분 계산용)
    private long _lastCpuTimeMs, _lastGen0, _lastGen1, _lastGen2, _lastGcPauseMs, _lastPoolCompleted;

    // CPU 사용률의 기준점
    private TimeSpan _cpuBase;
    private long _wallBase;

    private Timer? _timer;
    private bool _disposed;

    /// <param name="registry">지표를 올릴 저장소. null 이면 <see cref="MetricRegistry.Default"/>.</param>
    /// <param name="prefix">모든 지표 이름 앞에 붙일 머리말(예: "zone_"). 영문/숫자/밑줄.</param>
    public ProcessStatsCollector(MetricRegistry? registry = null, string prefix = "")
    {
        MetricRegistry r = registry ?? MetricRegistry.Default;
        _cpuUsage = r.Gauge(prefix + "process_cpu_usage_ratio", "CPU usage of this process since the previous sample (0..1 of all processors)");
        _cpuTimeMs = r.Counter(prefix + "process_cpu_time_ms_total", "CPU time used by this process in milliseconds");
        _workingSet = r.Gauge(prefix + "process_working_set_bytes", "Physical memory mapped to this process");
        _gcHeap = r.Gauge(prefix + "dotnet_gc_heap_bytes", "Bytes currently allocated on the managed heap");
        _gcCommitted = r.Gauge(prefix + "dotnet_gc_committed_bytes", "Bytes committed by the GC as of the last collection");
        _gen0 = r.Counter(prefix + "dotnet_gc_collections_gen0_total", "GC collections of generation 0 or higher");
        _gen1 = r.Counter(prefix + "dotnet_gc_collections_gen1_total", "GC collections of generation 1 or higher");
        _gen2 = r.Counter(prefix + "dotnet_gc_collections_gen2_total", "GC collections of generation 2");
        _gcPauseMs = r.Counter(prefix + "dotnet_gc_pause_ms_total", "Total time paused for GC in milliseconds");
        _poolThreads = r.Gauge(prefix + "dotnet_threadpool_threads", "Thread pool threads");
        _poolQueue = r.Gauge(prefix + "dotnet_threadpool_queue_length", "Work items waiting in the thread pool queue");
        _poolCompleted = r.Counter(prefix + "dotnet_threadpool_completed_total", "Work items completed by the thread pool");

        _process.Refresh();
        _cpuBase = _process.TotalProcessorTime;
        _wallBase = Stopwatch.GetTimestamp();
    }

    /// <summary>
    /// 바로 한 번 수집하고 이후 <paramref name="interval"/>마다 수집한다. CPU 사용률은 첫 주기가 지나야 나온다.
    /// </summary>
    /// <param name="interval">수집 주기. 100ms 이상.</param>
    public void Start(TimeSpan interval)
    {
        if (interval.TotalMilliseconds < MinIntervalMs || interval.TotalMilliseconds > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(interval), interval, "수집 주기는 100ms 이상, int.MaxValue ms 이하여야 한다");

        lock (_sync)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(ProcessStatsCollector));
            if (_timer != null)
                throw new InvalidOperationException("이미 시작했다");

            CollectCore();
            _timer = new Timer(_ => OnTimer(), null, interval, interval);
        }
    }

    /// <summary>지금 값을 읽어 지표에 반영한다. Dispose 뒤에는 아무것도 하지 않는다.</summary>
    public void Collect()
    {
        lock (_sync)
        {
            if (!_disposed)
                CollectCore();
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
                return;
            _disposed = true;
            _timer?.Dispose();
            _timer = null;
            _process.Dispose();
        }
    }

    // 타이머 스레드에서 예외가 나가면 프로세스가 종료되므로 막는다. 이전 수집이 아직 돌고 있으면 이번 주기는 건너뛴다.
    private void OnTimer()
    {
        if (!Monitor.TryEnter(_sync))
            return;

        try
        {
            if (!_disposed)
                CollectCore();
        }
        catch (Exception ex)
        {
            LogThrottle.Warning("processstats.collect-failed", 60_000, "[ProcessStats] collect failed: {0}", ex.Message);
        }
        finally
        {
            Monitor.Exit(_sync);
        }
    }

    private void CollectCore()
    {
        _process.Refresh();
        TimeSpan cpu = _process.TotalProcessorTime;
        long wall = Stopwatch.GetTimestamp();

        // 간격이 너무 짧으면 오차가 커서 사용률은 그대로 두고 기준점도 옮기지 않는다.
        double elapsedMs = (wall - _wallBase) * 1000.0 / Stopwatch.Frequency;
        if (elapsedMs >= MinIntervalMs)
        {
            double ratio = (cpu - _cpuBase).TotalMilliseconds / (elapsedMs * Environment.ProcessorCount);
            _cpuUsage.Set(Math.Clamp(ratio, 0.0, 1.0));
            _cpuBase = cpu;
            _wallBase = wall;
        }

        Advance(_cpuTimeMs, ref _lastCpuTimeMs, (long)cpu.TotalMilliseconds);
        _workingSet.Set(Environment.WorkingSet);

        _gcHeap.Set(GC.GetTotalMemory(forceFullCollection: false));
        _gcCommitted.Set(GC.GetGCMemoryInfo().TotalCommittedBytes);
        Advance(_gen0, ref _lastGen0, GC.CollectionCount(0));
        Advance(_gen1, ref _lastGen1, GC.CollectionCount(1));
        Advance(_gen2, ref _lastGen2, GC.CollectionCount(2));
        Advance(_gcPauseMs, ref _lastGcPauseMs, (long)GC.GetTotalPauseDuration().TotalMilliseconds);

        _poolThreads.Set(ThreadPool.ThreadCount);
        _poolQueue.Set(ThreadPool.PendingWorkItemCount);
        Advance(_poolCompleted, ref _lastPoolCompleted, ThreadPool.CompletedWorkItemCount);
    }

    // 누적값을 카운터에 증가분으로 더한다. 누적값 자체를 잘라 비교하므로 소수점 아래가 버려져 쌓이는 오차는 없다.
    private static void Advance(Counter counter, ref long last, long total)
    {
        if (total <= last)
            return;
        counter.Inc(total - last);
        last = total;
    }
}
