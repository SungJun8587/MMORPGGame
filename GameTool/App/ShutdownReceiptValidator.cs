using System;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace GameTool.App;

// Pure, fail-closed receipt validation shared by GameTool and the test runner.
internal static class ShutdownReceiptValidator
{
    internal static bool ValidateFile(string key, string path, int expectedPid, int expectedExitCode, out string reason)
    {
        reason = "";
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            { reason = "종료 영수증 파일 누락"; return false; }
            if (new FileInfo(path).Length > 1024 * 1024)
            { reason = "종료 영수증 크기 제한 초과"; return false; }
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            return Validate(key, doc.RootElement, expectedPid, expectedExitCode, out reason);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        { reason = $"종료 영수증 읽기 오류: {ex.Message}"; return false; }
    }

    internal static bool Validate(string key, JsonElement root, int expectedPid, int expectedExitCode, out string reason)
    {
        reason = "";
        if (expectedExitCode != 0) { reason = "비정상 종료 코드"; return false; }
        if (root.ValueKind != JsonValueKind.Object ||
            !IntegerEquals(root, "schemaVersion", 1) ||
            !IntegerEquals(root, "processId", expectedPid) ||
            !IntegerEquals(root, "exitCode", expectedExitCode))
        { reason = "스키마/PID/종료 코드 불일치"; return false; }
        if (!root.TryGetProperty("hooks", out var hooks) || hooks.ValueKind != JsonValueKind.Array ||
            !hooks.EnumerateArray().Any(h => h.ValueKind == JsonValueKind.Object &&
                StringEquals(h, "name", "server-stop") && StringEquals(h, "outcome", "Completed")))
        { reason = "server-stop 완료 훅 누락"; return false; }
        return ShutdownDiagnosticsValidator.ValidateShutdownDiagnostics(key, root, out reason);
    }

    private static bool IntegerEquals(JsonElement root, string name, int expected) =>
        root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number &&
        v.TryGetInt32(out var actual) && actual == expected;

    private static bool StringEquals(JsonElement root, string name, string expected) =>
        root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String &&
        string.Equals(v.GetString(), expected, StringComparison.Ordinal);
}
