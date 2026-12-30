using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Game.Tool;

internal sealed partial class ServerManagerDialog
{
    // These values are observations, not authorization to control a process.
    private readonly Dictionary<int, (int ZoneId, DateTime StartedUtc)> detectedZoneIds = new();

    private static DateTime? ProcessStartUtc(int pid)
    {
        try { using var process = Process.GetProcessById(pid); return process.HasExited ? null : process.StartTime.ToUniversalTime(); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return null; }
    }

    private bool TryGetDetectedZoneId(int pid, out int zoneId)
    {
        zoneId = 0;
        // Our own launch used an explicit zone argument; this is not inferred from another process.
        foreach (var pair in owned)
            if (pair.Key.StartsWith("Zone ", StringComparison.Ordinal) && !HasExited(pair.Value) && pair.Value.Id == pid
                && int.TryParse(pair.Key[5..], out zoneId)) return true;
        if (!detectedZoneIds.TryGetValue(pid, out var identity)) return false;
        if (ProcessStartUtc(pid) != identity.StartedUtc) { detectedZoneIds.Remove(pid); return false; }
        zoneId = identity.ZoneId; return true;
    }

    private async Task DiscoverServerIdentityAndPortsAsync(Button button)
    {
        if (closing || IsDisposed || projectRoot.Length == 0) return;
        button.Enabled = false;
        try
        {
            detectedZoneIds.Clear(); // Never reuse an old PID-to-Zone mapping after a failed query.
            var before = new Dictionary<int, DateTime>();
            foreach (string name in new[] { "Game.ZoneServer", "dotnet" })
                foreach (var candidateProcess in Process.GetProcessesByName(name))
                    using (candidateProcess)
                    {
                        try { if (!candidateProcess.HasExited) before[candidateProcess.Id] = candidateProcess.StartTime.ToUniversalTime(); }
                        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                    }
            // Win32_Process provides the command line of an existing process. Do not infer
            // a Zone ID from the executable filename or from a single running instance.
            var info = new ProcessStartInfo("powershell.exe")
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            info.ArgumentList.Add("-NoProfile");
            info.ArgumentList.Add("-NonInteractive");
            info.ArgumentList.Add("-Command");
            info.ArgumentList.Add(
                "Get-CimInstance Win32_Process | Where-Object { $_.Name -eq 'Game.ZoneServer.exe' -or $_.Name -eq 'dotnet.exe' } | Select-Object ProcessId,Name,CommandLine | ConvertTo-Json -Compress -Depth 3");
            using var process = new Process { StartInfo = info };
            if (process.Start())
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                using var terminateOnTimeout = timeout.Token.Register(() =>
                { try { if (!process.HasExited) process.Kill(true); } catch (InvalidOperationException) { } catch (System.ComponentModel.Win32Exception) { } });
                var outputTask = process.StandardOutput.ReadToEndAsync(timeout.Token);
                var errorTask = process.StandardError.ReadToEndAsync(timeout.Token);
                await process.WaitForExitAsync(timeout.Token);
                string output = await outputTask;
                _ = await errorTask;
                if (process.ExitCode == 0 && !string.IsNullOrWhiteSpace(output))
                {
                    var ids = new Dictionary<int, (int ZoneId, DateTime StartedUtc)>();
                    using var document = JsonDocument.Parse(output);
                    var items = document.RootElement.ValueKind == JsonValueKind.Array
                        ? document.RootElement.EnumerateArray().ToArray()
                        : new[] { document.RootElement };
                    foreach (var item in items)
                    {
                        if (!item.TryGetProperty("ProcessId", out var pidNode)
                            || !pidNode.TryGetInt32(out int pid)
                            || !item.TryGetProperty("CommandLine", out var commandNode)
                            || commandNode.ValueKind != JsonValueKind.String) continue;
                        string command = commandNode.GetString() ?? "";
                        if (!command.Contains("Game.ZoneServer", StringComparison.OrdinalIgnoreCase)) continue;
                        // Accept only an explicit --zone-id, --zone or --zoneId argument.
                        // Ambiguous/unavailable arguments remain unverified.
                        var matches = Regex.Matches(command,
                            @"(?:^|\s)--(?:zone-id|zoneId|zone)(?:=|\s+)(\d+)(?=\s|$)",
                            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                        if (matches.Count == 1 && int.TryParse(matches[0].Groups[1].Value, out int id)
                            && id >= 1 && id <= 100 && before.TryGetValue(pid, out var startedUtc) && ProcessStartUtc(pid) == startedUtc) ids[pid] = (id, startedUtc);
                    }
                    detectedZoneIds.Clear();
                    foreach (var pair in ids) detectedZoneIds[pair.Key] = pair.Value;
                    Log($"Zone ID 명령줄 확인: {ids.Count}개 (명시적 인수 없는 프로세스는 미확인)");
                }
                else Log("프로세스 명령줄 조회 실패 또는 결과 없음. Zone ID는 미확인 상태를 유지합니다. PowerShell/CIM 접근 권한을 확인하세요.");
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception
            or IOException or JsonException or OperationCanceledException or InvalidOperationException)
        {
            Log($"Zone ID 조회 실패: {ex.Message}");
        }
        finally
        {
            if (!closing && !IsDisposed)
            {
                DiscoverTcpPorts();
                UpdateStates();
                button.Enabled = true;
            }
        }
    }

    private void DiscoverTcpPorts()
    {
        foreach (var (role, control) in new[]
        {
            ("AccountServer", accountPort), ("GatewayServer", gatewayPort), ("ZoneServer", zonePort)
        })
        {
            // Never overwrite a port manually entered by the operator.
            if (control.Value != 0) continue;
            var paths = new[]
            {
                Path.Combine(projectRoot, "GameServer", role, "Config",
                    role == "GatewayServer" ? "gatewayserver_config.json" : "zoneserver_config.json"),
                Path.Combine(projectRoot, "GameServer", role, "appsettings.json"),
                Path.Combine(projectRoot, "GameServer", role, "appsettings.Development.json")
            };
            var candidates = new HashSet<int>();
            foreach (string path in paths.Where(File.Exists))
            {
                try
                {
                    if (new FileInfo(path).Length > 1024 * 1024) continue;
                    using var document = JsonDocument.Parse(File.ReadAllText(path));
                    CollectListenPorts(document.RootElement, candidates);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
                {
                    Log($"{role} 포트 설정 읽기 실패 ({Path.GetFileName(path)}): {ex.Message}");
                }
            }
            if (candidates.Count == 1)
            {
                control.Value = candidates.Single();
                Log($"{role}: TCP 포트 {control.Value} 자동 탐지 (설정 파일 기반, 실제 리스너 미검증)");
            }
            else if (candidates.Count > 1)
                Log($"{role}: TCP 포트 후보 {string.Join(", ", candidates.OrderBy(x => x))}개 중 단일 포트를 확정할 수 없습니다.");
            else Log($"{role}: 명시적 TCP 리스닝 포트 설정을 찾지 못했습니다.");
        }
    }

    private static void CollectListenPorts(JsonElement node, HashSet<int> ports)
    {
        if (node.ValueKind != JsonValueKind.Object) return;
        foreach (var property in node.EnumerateObject())
        {
            string name = property.Name;
            var value = property.Value;
            if (name.Equals("Urls", StringComparison.OrdinalIgnoreCase)
                || name.Equals("ListenUrl", StringComparison.OrdinalIgnoreCase)
                || name.Equals("ListenUrls", StringComparison.OrdinalIgnoreCase))
            {
                if (value.ValueKind == JsonValueKind.String)
                {
                    foreach (string part in (value.GetString() ?? "").Split(';'))
                        if (Uri.TryCreate(part, UriKind.Absolute, out var uri)
                            && (uri.Scheme == "http" || uri.Scheme == "https")
                            && uri.Port > 0 && uri.Port <= 65535) ports.Add(uri.Port);
                }
            }
            else if (name.Equals("ListenPort", StringComparison.OrdinalIgnoreCase)
                || name.Equals("TcpListenPort", StringComparison.OrdinalIgnoreCase))
            {
                if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int port)
                    && port > 0 && port <= 65535) ports.Add(port);
            }
            else if (value.ValueKind == JsonValueKind.Object)
                CollectListenPorts(value, ports);
        }
    }
}
