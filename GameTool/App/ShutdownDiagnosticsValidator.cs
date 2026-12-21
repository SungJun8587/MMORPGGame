using System;

namespace GameTool.App;

internal static class ShutdownDiagnosticsValidator
{
    internal static bool ValidateShutdownDiagnostics(string key, System.Text.Json.JsonElement receipt, out string reason)
    {
        reason = "";
        if (key == "Account") return true; // ASP.NET Core host receipt; no save-barrier schema.
        if (!receipt.TryGetProperty("diagnostics", out var d) || d.ValueKind != System.Text.Json.JsonValueKind.Object)
        { reason = "diagnostics 누락"; return false; }
        static bool IsTrue(System.Text.Json.JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.True;
        static bool Zero(System.Text.Json.JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.Number &&
            v.TryGetInt64(out long n) && n == 0;
        if (!IsTrue(d, "available")) { reason = "저장 진단 사용 불가"; return false; }
        if (key == "Gateway")
        {
            if (!IsTrue(d, "flushSucceeded")) { reason = "flush 미완료"; return false; }
            if (!Zero(d, "pendingAfterFlush")) { reason = "flush 후 저장 대기 건수 존재 또는 값 누락"; return false; }
            if (!Zero(d, "droppedAfterFlush")) { reason = "저장 누락 건수 존재 또는 값 누락"; return false; }
        }
        else if (key.StartsWith("Zone ", StringComparison.Ordinal))
        {
            if (!IsTrue(d, "saveBarrierCompleted")) { reason = "저장 ACK 배리어 미완료"; return false; }
            if (!Zero(d, "awaitingAckAtStop")) { reason = "미확인 ACK 존재 또는 값 누락"; return false; }
            if (!Zero(d, "dirtyAtStop")) { reason = "미저장 데이터 존재 또는 값 누락"; return false; }
            if (!Zero(d, "shutdownAckTimeouts")) { reason = "종료 중 ACK 타임아웃 또는 값 누락"; return false; }
            if (!Zero(d, "shutdownSendFailures")) { reason = "종료 중 저장 전송 실패 또는 값 누락"; return false; }
        }
        else { reason = "알 수 없는 서버 유형"; return false; }
        return true;
    }

}
