using System;

namespace GameViewer.Core.Logic
{
    // UI-thread-owned per-context circuit, monotonic milliseconds supplied by caller.
    // Only actual failures consume the hard-fault budget. Cold resources, busy PBO
    // and expensive successful work are recoverable and never count as GL faults.
    public sealed class GpuFeatureHealth
    {
        private int faultStreak, slowStreak, misses;
        public long Attempts { get; private set; }
        public long Accepted { get; private set; }
        public long Deferred { get; private set; }
        public long Faults { get; private set; }
        public long Slow { get; private set; }
        public long RetryAt { get; private set; }
        public bool Quarantined { get; private set; }
        public double AverageMs { get; private set; }

        public bool CanTry(long now) => !Quarantined && now >= RetryAt;

        public void Record(long now, double elapsedMs, bool accepted, double slowLimitMs)
        {
            ++Attempts;
            if (accepted)
            {
                ++Accepted; misses = 0; faultStreak = 0;
            }
            else
            {
                ++Deferred;
                // Permit cache warm-up but stop scanning cold/unsupported
                // candidates continuously if no useful transactions result.
                misses = Math.Min(16, misses + 1);
                if (misses >= 4) Delay(now, Math.Min(2000, 100 * misses));
            }
            if (!double.IsFinite(elapsedMs) || elapsedMs < 0) return;
            AverageMs = Attempts == 1 ? elapsedMs : AverageMs * .875 + elapsedMs * .125;
            if (elapsedMs > slowLimitMs)
            {
                ++Slow;
                slowStreak = Math.Min(6, slowStreak + 1);
                Delay(now, Math.Min(8000, 250 * (1 << slowStreak)));
            }
            else if (accepted) slowStreak = Math.Max(0, slowStreak - 1);
        }

        public void Fault(long now)
        {
            ++Faults;
            faultStreak = Math.Min(3, faultStreak + 1);
            // After repeated actual faults, wait for a new GL context generation.
            if (faultStreak >= 3) Quarantined = true;
            else Delay(now, 1000L << faultStreak);
        }

        private void Delay(long now, long delay)
        {
            long until = now > long.MaxValue - delay ? long.MaxValue : now + delay;
            RetryAt = Math.Max(RetryAt, until);
        }

        public string Report(long now) => FormattableString.Invariant(
            $"attempt={Attempts},ok={Accepted},deferred={Deferred},fault={Faults},slow={Slow},avgMs={AverageMs:F2},retryMs={Math.Max(0L, RetryAt-now)},quarantined={Quarantined}");
    }
}
