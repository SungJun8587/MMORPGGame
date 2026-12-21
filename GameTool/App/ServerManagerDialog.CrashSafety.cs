using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text;
using System.Windows.Forms;

namespace Game.Tool;

internal sealed partial class ServerManagerDialog
{
    // No automatic restart: an unexpected exit requires explicit operator acknowledgement.
    private readonly HashSet<string> crashHolds = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Queue<DateTime>> crashWindows = new(StringComparer.OrdinalIgnoreCase);
    private const int CrashWindowMinutes = 10;
    private const int CrashThreshold = 3;
    private const int HoldSchemaVersion = 1;
    private static string CrashHoldFile => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MMORPGGame", "GameTool", "CrashReports", "restart-holds.json");

    private sealed class CrashHoldState
    {
        public int SchemaVersion { get; set; }
        public string[]? BlockedServers { get; set; }
        public DateTime SavedUtc { get; set; }
    }

    private void LoadCrashHolds()
    {
        string file = CrashHoldFile;
        if (!File.Exists(file)) return;
        try
        {
            var state = JsonSerializer.Deserialize<CrashHoldState>(File.ReadAllText(file, Encoding.UTF8));
            if (state?.SchemaVersion != HoldSchemaVersion || state.BlockedServers == null ||
                state.BlockedServers.Any(x => string.IsNullOrWhiteSpace(x) ||
                    (x != "Account" && x != "Gateway" && !IsZoneKey(x))))
                throw new InvalidDataException("차단 상태 파일 형식이 올바르지 않습니다.");
            foreach (string key in state.BlockedServers) crashHolds.Add(key);
            if (crashHolds.Count > 0)
                Log("이전 실행에서 저장된 서버 재시작 차단을 복원했습니다: " + string.Join(", ", crashHolds.OrderBy(x => x)));
        }
        catch (Exception ex)
        {
            // Fail closed: never silently clear an unreadable safety state.
            crashHolds.Add("Account"); crashHolds.Add("Gateway");
            for (int i = 1; i <= 100; i++) crashHolds.Add("Zone " + i);
            Log("차단 상태 복원 실패: " + ex.Message + ". 안전을 위해 서버 실행을 차단합니다. 파일을 확인한 뒤 차단 해제하세요.");
        }
    }

    private static bool IsZoneKey(string key)
    {
        if (!key.StartsWith("Zone ", StringComparison.OrdinalIgnoreCase)) return false;
        return int.TryParse(key.Substring(5), out int zoneId) && zoneId > 0;
    }

    private bool SaveCrashHolds()
    {
        string file = CrashHoldFile;
        string temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            var state = new CrashHoldState
            {
                SchemaVersion = HoldSchemaVersion,
                BlockedServers = crashHolds.OrderBy(x => x).ToArray(),
                SavedUtc = DateTime.UtcNow
            };
            File.WriteAllText(temp, JsonSerializer.Serialize(state, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
            File.Move(temp, file, true);
            return true;
        }
        catch (Exception ex)
        {
            Log("재시작 차단 상태 저장 실패: " + ex.Message + ". 다음 실행 시 안전 상태를 확인하세요.");
            return false;
        }
        finally { try { if (File.Exists(temp)) File.Delete(temp); } catch (IOException) { } }
    }

    private void RecordUnexpectedExit(string key, Process process)
    {
        crashHolds.Add(key);
        SaveCrashHolds();
        DateTime now = DateTime.UtcNow;
        if (!crashWindows.TryGetValue(key, out var times))
            crashWindows[key] = times = new Queue<DateTime>();
        while (times.Count > 0 && now - times.Peek() > TimeSpan.FromMinutes(CrashWindowMinutes))
            times.Dequeue();
        times.Enqueue(now);
        int? exitCode = null;
        try { exitCode = process.ExitCode; } catch (InvalidOperationException) { }
        string? receiptPath = shutdownReceipts.TryGetValue(key, out var path) ? path : null;
        string reportPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MMORPGGame", "GameTool", "CrashReports");
        try
        {
            Directory.CreateDirectory(reportPath);
            string file = Path.Combine(reportPath, now.ToString("yyyyMMddTHHmmssfffffff") + "_" + Guid.NewGuid().ToString("N") + ".json");
            var report = new
            {
                schemaVersion = 1,
                server = key,
                processId = process.Id,
                observedUtc = now,
                exitCode,
                expected = false,
                restartBlocked = true,
                recentCrashCount = times.Count,
                crashWindowMinutes = CrashWindowMinutes,
                repeatedCrash = times.Count >= CrashThreshold,
                receiptPath, // For investigation only; not evidence of a successful shutdown.
                note = "Unexpected process exit. No automatic restart performed."
            };
            File.WriteAllText(file, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
            Log($"{key}: 장애 보고서 저장: {file}");
        }
        catch (Exception ex) { Log($"{key}: 장애 보고서 저장 실패: {ex.Message}"); }
        if (times.Count >= CrashThreshold)
            Log($"{key}: 최근 {CrashWindowMinutes}분 동안 {times.Count}회 비정상 종료. 반복 장애로 판단합니다.");
    }

    private bool HasCrashHold(IEnumerable<string> keys)
    {
        var blocked = keys.Where(crashHolds.Contains).ToArray();
        if (blocked.Length == 0) return false;
        Log("비정상 종료 확인이 필요하여 실행/재시작을 차단했습니다: " + string.Join(", ", blocked));
        return true;
    }

    private void AcknowledgeCrashHold()
    {
        if (crashHolds.Count == 0)
        {
            MessageBox.Show(this, "확인이 필요한 비정상 종료 기록이 없습니다.");
            return;
        }
        var keys = crashHolds.OrderBy(x => x).ToArray();
        string message = "다음 서버에서 비정상 종료가 감지되었습니다:\n" + string.Join(", ", keys)
            + "\n\n저장 상태와 장애 로그를 직접 확인한 경우에만 차단을 해제하세요."
            + "\n차단을 해제해도 서버를 자동으로 실행하지 않습니다.";
        if (MessageBox.Show(this, message, "장애 재시작 차단 해제", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
            return;
        var previous = crashHolds.ToArray();
        crashHolds.Clear();
        if (!SaveCrashHolds())
        {
            foreach (var key in previous) crashHolds.Add(key);
            MessageBox.Show(this, "차단 상태를 디스크에 저장하지 못했습니다. 차단을 유지합니다.", "차단 해제 실패", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }
        Log("운영자가 비정상 종료 차단을 해제했습니다. 서버는 자동으로 시작되지 않습니다.");
    }
}
