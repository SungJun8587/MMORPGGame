using System;
using System.Threading;
using Core.Redis;
using Core.Util;

namespace Game.GatewayServer;

public sealed partial class GatewayServerMain
{
    private long _nextAdmissionDiagnostics;
    private long _admissionRetryAttempts, _admissionRecoveryGranted,
        _admissionRecoveryRejected, _admissionRecoveryUnavailable, _admissionRecoveryExceptions;

    private void CountAdmissionRecovery(ZoneAdmissionResult result)
    {
        if (result == ZoneAdmissionResult.Granted) Interlocked.Increment(ref _admissionRecoveryGranted);
        else if (result == ZoneAdmissionResult.Rejected) Interlocked.Increment(ref _admissionRecoveryRejected);
        else Interlocked.Increment(ref _admissionRecoveryUnavailable);
    }

    // Maintenance thread only. Observational snapshot; never releases a reservation.
    private void ReportAdmissionDiagnostics(long now)
    {
        if (now < _nextAdmissionDiagnostics) return;
        _nextAdmissionDiagnostics = now + 30000;
        int total = 0, exposed = 0, closed = 0, leaving = 0, suspect = 0, staleZone = 0, recovering = 0;
        long oldestLeave = 0, oldest = 0;
        foreach (var binding in _admissionBindings)
        {
            var b = binding.Value;
            total++;
            string state = b.DiagnosticState;
            if (state == "Exposed") exposed++;
            if (state == "Closed") closed++;
            oldest = Math.Max(oldest, b.AgeMs(now));
            bool current = b.CurrentZone;
            if (!current) staleZone++;
            if (b.RecoveryRunning) recovering++;
            if (b.LeaveRequested)
            {
                leaving++;
                long age = b.LeaveAgeMs(now);
                oldestLeave = Math.Max(oldestLeave, age);
                if (age >= 120000 || !current) suspect++;
            }
            else if (!current && state != "Closed") suspect++;
        }
        if (total == 0 && Interlocked.Read(ref _admissionRetryAttempts) == 0) return;
        LogThrottle.Warning("gw.admission-diagnostics", 30000,
            "[Admission] tracked={0} exposed={1} closed={2} leaving={3} suspect={4} staleZone={5} recovering={6} oldestMs={7} oldestLeaveMs={8} retries={9} granted={10} rejected={11} unavailable={12} exceptions={13}",
            total, exposed, closed, leaving, suspect, staleZone, recovering, oldest, oldestLeave,
            Interlocked.Read(ref _admissionRetryAttempts), Interlocked.Read(ref _admissionRecoveryGranted),
            Interlocked.Read(ref _admissionRecoveryRejected), Interlocked.Read(ref _admissionRecoveryUnavailable),
            Interlocked.Read(ref _admissionRecoveryExceptions));
    }
}
