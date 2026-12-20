using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Game.Tool;

/// <summary>
/// GT33: Queue process output and update the WinForms control once per timer tick.
/// Must be constructed and disposed on the UI thread.
/// </summary>
internal sealed class BatchedExecutionOutput : IDisposable
{
    private const int MaxPendingLines = 12000;
    // Bound the size of each UI-only line. Disk logging is unaffected.
    private const int MaxUiLineCharacters = 8192;
    private const int MaxFinalDrainBatches = 40;
    private const int NormalLinesPerTick = 600;
    private const int BusyLinesPerTick = 1200;
    private const int CriticalLinesPerTick = 1800;
    private readonly object gate = new();
    private readonly Queue<string> pending = new();
    // Used exclusively on the UI thread; avoids a fresh builder allocation per tick.
    private readonly StringBuilder batchBuilder = new(32 * 1024);
    private readonly TextBox target;
    private readonly Timer timer;
    private bool disposed;
    private int dropped;
    private long receivedTotal;
    private long displayedTotal;
    private long droppedTotal;
    private readonly Stopwatch throughputClock = Stopwatch.StartNew();
    private long lastSampleMilliseconds;
    private long lastReceivedSample;
    private long lastDisplayedSample;
    private double inputLinesPerSecond;
    private double outputLinesPerSecond;
    internal event Action<OutputMetrics>? MetricsUpdated;

    internal readonly record struct OutputMetrics(
        long Received, long Displayed, long Dropped, int Pending,
        double InputPerSecond, double OutputPerSecond, string Pressure);


    internal BatchedExecutionOutput(TextBox target)
    {
        this.target = target;
        timer = new Timer { Interval = 80 };
        timer.Tick += (_, _) => Flush();
        timer.Start();
    }

    // Called from either UI or worker thread; no WinForms API access here.
    internal void Enqueue(string line)
    {
        lock (gate)
        {
            if (disposed) return;
            receivedTotal++;
            if (pending.Count >= MaxPendingLines)
            {
                pending.Dequeue();
                dropped++;
                droppedTotal++;
            }
            if (line.Length > MaxUiLineCharacters)
                line = line[..MaxUiLineCharacters] + " … [화면 표시 잘림: 전체 로그는 파일 참조]";
            pending.Enqueue(line);
        }
    }

    internal void Reset()
    {
        lock (gate)
        {
            pending.Clear(); dropped = 0;
            receivedTotal = 0; displayedTotal = 0; droppedTotal = 0;
            lastSampleMilliseconds = throughputClock.ElapsedMilliseconds;
            lastReceivedSample = 0; lastDisplayedSample = 0;
            inputLinesPerSecond = 0; outputLinesPerSecond = 0;
        }
        MetricsUpdated?.Invoke(new OutputMetrics(0, 0, 0, 0, 0, 0, "정상"));
    }

    /// <summary>
    /// Drains all queued output on the UI thread when a process completes.
    /// Unlike a normal tick, this does not leave trailing status lines pending.
    /// </summary>
    // Yield between bounded chunks so WinForms can process paint and input
    // messages even when the queue is full at process completion.
    internal async Task FlushRemainingAsync()
    {
        // Never let a continuously producing process monopolize completion.
        // A full queue takes at most 20 batches at normal drain budgets.
        for (int i = 0; i < MaxFinalDrainBatches; i++)
        {
            if (disposed || target.IsDisposed || target.Disposing) return;
            int count;
            lock (gate) count = pending.Count;
            if (count == 0) { Flush(); return; }
            Flush();
            await Task.Yield();
        }
    }

    internal OutputMetrics GetMetrics()
    {
        lock (gate)
        {
            string pressure = pending.Count >= 9000 ? "과부하"
                : pending.Count >= 4000 ? "혼잡"
                : "정상";
            return new OutputMetrics(receivedTotal, displayedTotal, droppedTotal,
                pending.Count, inputLinesPerSecond, outputLinesPerSecond, pressure);
        }
    }

    private void Flush()
    {
        if (disposed || target.IsDisposed || target.Disposing) return;
        batchBuilder.Clear();
        lock (gate)
        {
            if (dropped != 0)
            {
                batchBuilder.Append("[화면 출력 대기열 초과: ").Append(dropped)
                    .Append("줄 생략. 전체 로그는 파일을 확인하세요.]")
                    .AppendLine();
                dropped = 0;
            }
            // Adaptive drain rate: react to backlog without increasing timer
            // frequency or allocating an additional worker thread.
            int budget = pending.Count >= 9000 ? CriticalLinesPerTick
                : pending.Count >= 4000 ? BusyLinesPerTick
                : NormalLinesPerTick;
            int count = Math.Min(budget, pending.Count);
            for (int i = 0; i < count; i++) batchBuilder.AppendLine(pending.Dequeue());
            displayedTotal += count;
            // Sample over >= 1 second to avoid noisy 80ms instantaneous rates.
            long now = throughputClock.ElapsedMilliseconds;
            long elapsed = now - lastSampleMilliseconds;
            if (elapsed >= 1000)
            {
                inputLinesPerSecond = (receivedTotal - lastReceivedSample) * 1000d / elapsed;
                outputLinesPerSecond = (displayedTotal - lastDisplayedSample) * 1000d / elapsed;
                lastReceivedSample = receivedTotal;
                lastDisplayedSample = displayedTotal;
                lastSampleMilliseconds = now;
            }
        }
        if (batchBuilder.Length != 0)
        {
            // A form may be closing while a queued UI update is being drained.
            if (target.IsDisposed || target.Disposing) return;
            BoundedExecutionOutput.AppendBatch(target, batchBuilder.ToString());
        }
        if (batchBuilder.Capacity > 512 * 1024)
            batchBuilder.Capacity = 64 * 1024;
        MetricsUpdated?.Invoke(GetMetrics());
    }

    public void Dispose()
    {
        lock (gate) { disposed = true; pending.Clear(); }
        timer.Stop();
        timer.Dispose();
    }
}
