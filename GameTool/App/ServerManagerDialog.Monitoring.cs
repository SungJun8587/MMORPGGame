using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Game.Tool;

internal sealed partial class ServerManagerDialog
{
    private readonly Dictionary<int, (TimeSpan Cpu, DateTime At, DateTime StartedUtc, double? Last)> cpuSamples = new();
    private readonly Dictionary<string, (int Port, DateTime CheckedUtc, string State)> tcpSamples = new(StringComparer.OrdinalIgnoreCase);
    private sealed record ProcessObservation(int[] ConfirmedPids, int[] CandidatePids, bool QueryFailed);
    private readonly Dictionary<string, ProcessObservation> processObservations = new(StringComparer.OrdinalIgnoreCase);
    private bool healthBusy;
    private DateTime lastHealthCheck = DateTime.MinValue;

    private int GetHealthPort(string key) => key.StartsWith("Zone ", StringComparison.Ordinal) ? (int)zonePort.Value
        : key == "Account" ? (int)accountPort.Value : (int)gatewayPort.Value;

    // TCP connection confirms only that the configured local port accepts connections.
    // It does not verify application-level readiness or identify the listening process.
    private async Task CheckHealthAsync()
    {
        if (healthBusy || closing || IsDisposed) return;
        healthBusy = true;
        lastHealthCheck = DateTime.UtcNow;
        try
        {
            foreach (DataGridViewRow row in grid.Rows.Cast<DataGridViewRow>().ToArray())
            {
                if (closing || IsDisposed) break;
                string key = row.Cells[0].Value?.ToString() ?? "";
                int port = GetHealthPort(key);
                if (port == 0) { row.Cells[4].Value = "포트 미설정"; tcpSamples.Remove(key); continue; }
                row.Cells[4].Value = "TCP 점검 중";
                try
                {
                    using var tcp = new TcpClient();
                    using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(800));
                    await tcp.ConnectAsync("127.0.0.1", port, timeout.Token);
                    if (!closing && !IsDisposed && row.DataGridView == grid && GetHealthPort(key) == port) { tcpSamples[key] = (port, DateTime.UtcNow, "TCP 포트 연결 성공"); row.Cells[4].Value = "TCP 포트 연결 성공"; }
                }
                catch (Exception ex) when (ex is SocketException or OperationCanceledException or System.IO.IOException)
                {
                    if (!closing && !IsDisposed && row.DataGridView == grid && GetHealthPort(key) == port) { tcpSamples[key] = (port, DateTime.UtcNow, "연결 실패"); row.Cells[4].Value = "연결 실패"; }
                }
            }
        }
        finally { healthBusy = false; }
    }

    // Read-only CPU sampling shared by exact-path and name-only observations.
    // The first sample is a baseline; it must not be reported as measured 0%.
    private double? SampleCpu(Process process)
    {
        var now = DateTime.UtcNow;
        var cpu = process.TotalProcessorTime;
        var startedUtc = process.StartTime.ToUniversalTime();
        double? percentage = null;
        if (cpuSamples.TryGetValue(process.Id, out var previous) && previous.StartedUtc == startedUtc)
        {
            double elapsed = (now - previous.At).TotalSeconds;
            if (elapsed <= 0.4) return previous.Last;
            if (cpu >= previous.Cpu)
                percentage = Math.Clamp(
                    (cpu - previous.Cpu).TotalSeconds / (elapsed * Environment.ProcessorCount) * 100.0,
                    0, 100);
        }
        cpuSamples[process.Id] = (cpu, now, startedUtc, percentage);
        if (cpuSamples.Count > 1024) foreach (int pid in cpuSamples.Where(p => now - p.Value.At > TimeSpan.FromMinutes(5)).Select(p => p.Key).ToArray()) cpuSamples.Remove(pid);
        return percentage;
    }

    // Observe only processes whose executable path exactly matches the selected build.
    // A process launched elsewhere is never added to owned and cannot be stopped here.
    // Zone ID cannot be inferred from the executable path; this is a process-level view.
    private Dictionary<string, List<(int Pid, double? Cpu, double MemoryMb)>> GetObservedProcesses()
    {
        var result = new Dictionary<string, List<(int Pid, double? Cpu, double MemoryMb)>>(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<int>();
        var paths = grid.Rows.Cast<DataGridViewRow>()
            .Select(r => r.Cells[1].Value?.ToString())
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => Path.GetFullPath(p!))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        foreach (var path in paths)
        {
            var name = Path.GetFileNameWithoutExtension(path);
            string role = name == "Game.AccountServer" ? "AccountServer"
                : name == "Game.GatewayServer" ? "GatewayServer" : "ZoneServer";
            string cfg = configuration.SelectedItem?.ToString() ?? "Release";
            var acceptable = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                path,
                Path.Combine(projectRoot, "GameServer", "Bin", cfg, name + ".exe"),
                Path.Combine(projectRoot, "GameServer", role, "bin", cfg, name + ".exe")
            };
            foreach (var process in Process.GetProcessesByName(name))
            {
                using (process)
                {
                    try
                    {
                        if (process.HasExited) continue;
                        var actual = process.MainModule?.FileName;
                        if (actual == null || !acceptable.Contains(Path.GetFullPath(actual))) continue;
                        double? percent = SampleCpu(process);
                        seen.Add(process.Id);
                        double memoryMb = process.WorkingSet64 / (1024.0 * 1024.0);
                        if (!result.TryGetValue(path, out var ids)) result[path] = ids = new List<(int, double?, double)>();
                        ids.Add((process.Id, percent, memoryMb));
                    }
                    catch (System.ComponentModel.Win32Exception) { /* access denied: unknown, never assume ownership */ }
                    catch (InvalidOperationException) { /* process exited */ }
                    catch (System.IO.IOException) { /* executable path unavailable */ }
                }
            }
        }
        // Candidate processes are sampled after this method returns. Avoid deleting
        // their baselines here; a bounded cleanup is performed in UpdateStates.
        return result;
    }

}
