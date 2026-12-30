using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using GameTool.App;

namespace Game.Tool;

internal sealed partial class ServerManagerDialog
{
    // Starts in dependency order. A TCP port of zero means process-stability-only readiness.
    // Never claims that a TCP handshake proves application-level readiness.
    private async Task StartSequenceAsync()
    {
        if (sequenceBusy || restartBusy || closing) return;
        if (HasCrashHold(new[] { "Account", "Gateway", Key("Zone") })) return;
        if (projectRoot.Length == 0) { MessageBox.Show(this, "프로젝트 루트를 찾지 못했습니다."); return; }
        var keys = new[] { "Account", "Gateway", Key("Zone") };
        var missing = keys.Where(k => !File.Exists(Executable(k.StartsWith("Zone ", StringComparison.Ordinal) ? "Zone" : k))).ToArray();
        if (missing.Length != 0)
        {
            MessageBox.Show(this, "실행 파일이 없습니다: " + string.Join(", ", missing) + "\n서버를 먼저 빌드하세요.");
            return;
        }
        if (MessageBox.Show(this,
            $"{string.Join(" → ", keys)} 순서로 시작합니다.\n포트 0은 프로세스 생존만 확인합니다. 서버 작업 폴더는 GameServer 루트입니다.\n계속하시겠습니까?",
            "순차 시작 확인", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        sequenceBusy = true;
        startSequence.Enabled = false;
        try
        {
            foreach (var key in keys)
            {
                if (closing || IsDisposed) return;
                if (owned.TryGetValue(key, out var current) && !HasExited(current))
                {
                    Log($"{key}: 이미 이 창에서 실행 중, 준비 상태 확인");
                }
                else
                {
                    // Do not launch a second copy when an externally owned process is detected.
                    var executable = Executable(key.StartsWith("Zone ", StringComparison.Ordinal) ? "Zone" : key);
                    if (GetObservedProcesses().TryGetValue(executable, out var others) && others.Count > 0)
                    {
                        Log($"{key}: 외부 실행 프로세스 발견. 중복 실행 방지를 위해 순차 시작 중단.");
                        return;
                    }
                    if (!TryStartServer(key, out current)) { Log($"{key}: 시작 실패, 후속 서버 실행 중단"); return; }
                }
                var ready = await WaitForReadyAsync(key, current!);
                if (!ready) { Log($"{key}: 준비 확인 실패 또는 시간 초과. 후속 서버 실행 중단 (기존 실행 프로세스는 유지)"); return; }
                Log($"{key}: 준비 확인 완료");
            }
            Log("순차 시작 완료. 서비스 수준 정상 여부는 서버 로그와 애플리케이션 Health Check로 별도 확인하세요.");
        }
        catch (Exception ex) { Log($"순차 시작 오류: {ex.Message}"); }
        finally { sequenceBusy = false; if (!closing && !IsDisposed) startSequence.Enabled = true; UpdateStates(); }
    }

    private async Task<bool> WaitForReadyAsync(string key, Process process)
    {
        int port = GetHealthPort(key);
        var deadline = DateTime.UtcNow.AddSeconds(20);
        // Allow the process a brief startup window even when TCP checks are disabled.
        await Task.Delay(1200);
        while (!closing && !IsDisposed && DateTime.UtcNow < deadline)
        {
            if (HasExited(process)) return false;
            if (port == 0) return true;
            try
            {
                using var tcp = new TcpClient();
                using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(700));
                await tcp.ConnectAsync("127.0.0.1", port, timeout.Token);
                if (!HasExited(process)) return true;
            }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException or IOException) { }
            await Task.Delay(700);
        }
        return false;
    }

    // Unique per launch; stale receipts cannot authorize a later restart.
    private readonly Dictionary<string, string> shutdownReceipts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> shutdownRequests = new(StringComparer.Ordinal);

    private bool TryStartServer(string key, out Process? process)
    {
        process = null;
        if (File.Exists(ServerTopologyCatalog.Marker(projectRoot))) { Log("통합 토폴로지 스택 실행 또는 복구 대기 중. 그룹·채널 관리에서 종료하세요."); return false; }
        if (HasCrashHold(new[] { key })) return false;
        string server = key.StartsWith("Zone ", StringComparison.Ordinal) ? "Zone" : key;
        string path = Executable(server);
        if (!File.Exists(path)) { Log($"실행 파일 없음: {path}"); return false; }
        try
        {
            string gameServerRoot = Path.Combine(projectRoot, "GameServer");
            if (!Directory.Exists(gameServerRoot)) { Log($"서버 루트 없음: {gameServerRoot}"); return false; }
            var info = new ProcessStartInfo(path)
            {
                WorkingDirectory = gameServerRoot,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            string? configName = server switch
            {
                "Gateway" => "gatewayserver_account_config.json",
                "Zone" => "zoneserver_config.json",
                _ => null
            };
            if (configName != null)
            {
                string configPath = Path.Combine(gameServerRoot, "Config", configName);
                if (!File.Exists(configPath)) { Log($"{key}: 설정 파일 없음: {configPath}"); return false; }
                info.ArgumentList.Add("--config");
                info.ArgumentList.Add(configPath);
            }
            if (server == "Zone")
            {
                info.ArgumentList.Add("--zone-id");
                info.ArgumentList.Add(zone.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
                info.ArgumentList.Add("--name");
                info.ArgumentList.Add("Zone" + zone.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
            // All three managed server types emit a per-launch shutdown receipt.
            string? receipt = Path.Combine(Path.GetTempPath(), "GameTool-Shutdown", Guid.NewGuid().ToString("N") + ".json");
            if (receipt != null) info.ArgumentList.Add("--shutdown-status-file=" + receipt);
            string request = Path.Combine(Path.GetTempPath(), "GameTool-Shutdown", Guid.NewGuid().ToString("N") + ".stop");
            Directory.CreateDirectory(Path.GetDirectoryName(request)!);
            info.ArgumentList.Add("--shutdown-request-file=" + request);
            process = Process.Start(info) ?? throw new InvalidOperationException("프로세스 시작 실패");
            Process launched = process;
            launched.OutputDataReceived += (_, e) => { if (e.Data is not null) LogFromServer(key, e.Data, false); };
            launched.ErrorDataReceived += (_, e) => { if (e.Data is not null) LogFromServer(key, e.Data, true); };
            launched.BeginOutputReadLine();
            launched.BeginErrorReadLine();
            shutdownRequests[key] = request;
            shutdownReceipts.Remove(key);
            if (receipt != null) shutdownReceipts[key] = receipt;
            expectedStops.Remove(key);
            previouslyRunning.Add(key);
            owned[key] = process;
            Log($"실행: {key}, PID={process.Id}, {path}");
            Log($"{key}: 작업 디렉터리={gameServerRoot}, 인수={string.Join(" ", info.ArgumentList.Select(a => a.Contains(' ') ? "\"" + a + "\"" : a))}");
            return true;
        }
        catch (Exception ex) { Log($"{key}: 실행 오류: {ex.Message}"); return false; }
    }

    private void StartSelected()
    {
        string? key = SelectedKey(); if (key == null) { MessageBox.Show(this, "서버를 선택하세요."); return; }
        if (owned.TryGetValue(key, out var existing) && !HasExited(existing)) { Log($"이미 실행 중: {key}"); return; }
        string server = key.StartsWith("Zone ", StringComparison.Ordinal) ? "Zone" : key;
        string path = Executable(server);
        if (!File.Exists(path)) { MessageBox.Show(this, $"Release/Debug 실행 파일을 찾을 수 없습니다. 먼저 서버를 빌드하세요.\n{path}"); return; }
        if (TryStartServer(key, out _)) UpdateStates();
    }
    private async Task StopSelectedAsync()
    {
        if (restartBusy || sequenceBusy) { Log("서버 작업이 진행 중입니다."); return; }
        var key = SelectedKey(); if (key == null || !owned.TryGetValue(key, out var p) || HasExited(p)) { Log("선택한 서버는 이 창에서 실행한 프로세스가 아닙니다."); return; }
        if (MessageBox.Show(this, $"{key} (PID {p.Id}) 종료를 요청하시겠습니까? 저장되지 않은 데이터가 손실될 수 있습니다.", "종료 확인", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
        expectedStops.Add(key);
        await StopAsync(key, p); UpdateStates();
    }
    private async Task StopAllAsync()
    {
        if (restartBusy || sequenceBusy) { Log("서버 작업이 진행 중입니다."); return; }
        var live = owned.Where(x => !HasExited(x.Value)).ToArray();
        if (live.Length == 0) { Log("이 창에서 실행한 서버가 없습니다."); return; }
        if (MessageBox.Show(this, $"이 창에서 실행한 {live.Length}개 서버의 종료를 요청하시겠습니까?", "일괄 종료 확인", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
        foreach (var entry in live.OrderByDescending(x => x.Key.StartsWith("Zone ", StringComparison.Ordinal) ? 2 : x.Key == "Gateway" ? 1 : 0))
        {
            expectedStops.Add(entry.Key);
            if (!await StopAsync(entry.Key, entry.Value))
            {
                Log($"일괄 종료 중단: {entry.Key} 정상 종료 또는 저장 검증 실패. 후속 서버 종료를 중단합니다.");
                break;
            }
        }
        UpdateStates();
    }
    // Restart is deliberately restricted to processes owned by this dialog.
    // Any failed graceful stop aborts the restart; no process is killed forcibly.
    private async Task RestartSequenceAsync()
    {
        if (restartBusy || sequenceBusy || closing || IsDisposed) return;
        if (HasCrashHold(new[] { "Account", "Gateway", Key("Zone") })) return;
        var keys = new[] { "Account", "Gateway", Key("Zone") };
        var running = keys.Where(k => owned.TryGetValue(k, out var p) && !HasExited(p)).ToArray();
        if (running.Length == 0)
        {
            MessageBox.Show(this, "이 창에서 실행한 서버가 없습니다. 먼저 순차 시작을 사용하세요.");
            return;
        }
        // Preflight before touching any running server: prevent a partial shutdown
        // when a restart target is missing or another instance is present.
        if (projectRoot.Length == 0)
        {
            Log("재시작 사전 검사 실패: 프로젝트 루트를 찾지 못했습니다.");
            return;
        }
        foreach (var key in running)
        {
            var server = key.StartsWith("Zone ", StringComparison.Ordinal) ? "Zone" : key;
            var executable = Executable(server);
            if (!File.Exists(executable))
            {
                Log($"재시작 사전 검사 실패: {key} 실행 파일 없음: {executable}");
                return;
            }
            if (GetObservedProcesses().TryGetValue(executable, out var observed) &&
                observed.Any(other => other.Pid != owned[key].Id))
            {
                Log($"재시작 사전 검사 실패: {key}와 같은 실행 파일의 다른 프로세스가 존재합니다.");
                return;
            }
        }
        Log("재시작 사전 검사 통과: 대상 실행 파일과 중복 프로세스를 확인했습니다.");
        if (MessageBox.Show(this,
            "관리 중인 서버를 Zone → Gateway → Account 순서로 정상 종료한 뒤 Account → Gateway → Zone 순서로 시작합니다.\n" +
            "종료 실패 시 즉시 중단하며 강제 종료하지 않습니다. 저장되지 않은 데이터가 손실될 수 있습니다.\n계속하시겠습니까?",
            "서버 안전 재시작", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
        restartBusy = true;
        restartSequence.Enabled = false;
        startSequence.Enabled = false;
        try
        {
            foreach (var key in keys.Reverse())
            {
                if (closing || IsDisposed) return;
                if (!owned.TryGetValue(key, out var p) || HasExited(p)) continue;
                Log($"재시작: {key} 정상 종료 요청");
                expectedStops.Add(key);
                if (!await TryStopForRestartAsync(key, p))
                {
                    expectedStops.Remove(key);
                    Log($"재시작 중단: {key} 종료 실패. 나머지 서버는 변경하지 않습니다.");
                    return;
                }
                Log($"재시작: {key} 종료 확인");
            }
            // Restart only the processes that were running when this operation began.
            // Starting previously stopped servers would unexpectedly change the deployment topology.
            foreach (var key in keys.Where(k => running.Contains(k)))
            {
                if (closing || IsDisposed) return;
                string server = key.StartsWith("Zone ", StringComparison.Ordinal) ? "Zone" : key;
                string path = Executable(server);
                if (!File.Exists(path)) { Log($"재시작 중단: 실행 파일 없음: {path}"); return; }
                // Do not start another copy if a process with the same executable is running externally.
                if (GetObservedProcesses().TryGetValue(path, out var others) && others.Count > 0)
                {
                    Log($"재시작 중단: {key} 외부 실행 프로세스 발견");
                    return;
                }
                if (!TryStartServer(key, out var process) || process == null)
                {
                    Log($"재시작 중단: {key} 실행 실패"); return;
                }
                if (!await WaitForReadyAsync(key, process))
                {
                    Log($"재시작 중단: {key} 준비 확인 실패. 이미 시작한 서버는 자동 종료하지 않습니다.");
                    return;
                }
                Log($"재시작: {key} 준비 확인 완료");
            }
            Log("관리 서버 순차 재시작 완료. 실제 서비스 정상 여부는 별도 확인이 필요합니다.");
        }
        catch (Exception ex) { Log($"재시작 오류: {ex.Message}"); }
        finally
        {
            restartBusy = false;
            if (!closing && !IsDisposed)
            {
                restartSequence.Enabled = true;
                startSequence.Enabled = true;
                UpdateStates();
            }
        }
    }

    private void LogFromServer(string key, string message, bool error)
    {
        if (closing || IsDisposed || !IsHandleCreated) return;
        try
        {
            BeginInvoke(new Action(() =>
            {
                if (!closing && !IsDisposed) Log($"[{key}{(error ? " ERROR" : "")}] {message}");
            }));
        }
        catch (InvalidOperationException) { }
    }

    private bool RequestGracefulStop(string key, Process process)
    {
        if (!shutdownRequests.TryGetValue(key, out string? request))
        {
            Log($"{key}: 이 실행에 연결된 종료 제어 경로가 없습니다. 강제 종료하지 않습니다.");
            return false;
        }
        try
        {
            // Verify ownership before writing. Never signal a process discovered externally.
            if (!owned.TryGetValue(key, out Process? current) || current.Id != process.Id)
                return false;
            Directory.CreateDirectory(Path.GetDirectoryName(request)!);
            File.WriteAllText(request, process.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
            Log($"{key}: 정상 종료 요청 전송 (PID {process.Id}); 저장 영수증을 기다립니다.");
            return true;
        }
        catch (Exception ex)
        {
            Log($"{key}: 종료 요청 실패: {ex.Message}");
            return false;
        }
    }

    private async Task<bool> TryStopForRestartAsync(string key, Process process)
    {
        try
        {
            if (HasExited(process)) return CheckSuccessfulExit(key, process);
            if (!RequestGracefulStop(key, process))
            {
                Log($"{key}: 정상 종료 요청 실패");
                return false;
            }
            int timeoutMs = (int)shutdownTimeout.Value * 1000;
            bool exited = await Task.Run(() => process.WaitForExit(timeoutMs));
            if (!exited)
            {
                Log($"{key}: {timeoutMs / 1000}초 안에 종료되지 않았습니다.");
                return false;
            }
            return CheckSuccessfulExit(key, process);
        }
        catch (Exception ex) { Log($"{key}: 종료 확인 오류: {ex.Message}"); return false; }
    }

    // A terminated process is not necessarily a successfully drained server.
    // ServerMain.Run returns a nonzero code when its shutdown hooks fail or time out.
    private bool CheckSuccessfulExit(string key, Process process)
    {
        bool success = CheckSuccessfulExitCore(key, process);
        RecordShutdownHistory(key, process, success);
        return success;
    }

    private bool CheckSuccessfulExitCore(string key, Process process)
    {
        try
        {
            int exitCode = process.ExitCode;
            if (exitCode == 0)
            {
                if (!shutdownReceipts.TryGetValue(key, out string? receiptPath))
                {
                    Log($"{key}: 종료 영수증 경로가 없습니다. 검증 실패.");
                    return false;
                }
                if (!ShutdownReceiptValidator.ValidateFile(key, receiptPath, process.Id, exitCode, out string reason))
                {
                    Log($"{key}: 종료 영수증 검증 실패 ({reason}). 재시작을 중단합니다.");
                    return false;
                }
                Log($"{key}: 종료 저장 진단 및 종료 훅 영수증 확인 (PID {process.Id})");
                Log($"{key}: 종료 코드 0 확인");
                return true;
            }
            Log($"{key}: 종료 코드 {exitCode} - 저장 또는 종료 훅 실패 가능성. 재시작을 중단합니다.");
            return false;
        }
        catch (Exception ex)
        {
            Log($"{key}: 종료 코드 확인 실패 ({ex.Message}). 안전을 위해 재시작을 중단합니다.");
            return false;
        }
    }

    private async Task<bool> StopAsync(string key, Process p)
    {
        try
        {
            if (HasExited(p)) return CheckSuccessfulExit(key, p);
            if (!RequestGracefulStop(key, p)) { expectedStops.Remove(key); Log($"{key}: 정상 종료 요청 실패. 강제 종료하지 않았습니다."); return false; }
            int timeoutMs = (int)shutdownTimeout.Value * 1000;
            if (await Task.Run(() => p.WaitForExit(timeoutMs)))
            {
                bool verified = CheckSuccessfulExit(key, p);
                Log(verified ? $"{key}: 종료 검증 통과 및 이력 저장" : $"{key}: 종료되었으나 검증 실패. 이력 확인 필요");
                return verified;
            }
            else { expectedStops.Remove(key); Log($"{key}: {timeoutMs / 1000}초 내 종료되지 않았습니다. 강제 종료하지 않았습니다."); return false; }
        }
        catch (Exception ex) { expectedStops.Remove(key); Log($"{key}: 종료 실패: {ex.Message}"); return false; }
    }
}
