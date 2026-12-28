using System;

namespace GameViewer.Core.Logic
{
    // Local submission cost comparison (not a GPU timestamp). Render-thread owned.
    // Compare only comparable operations; a cold/failed GPU attempt is a cost too.
    public sealed class GpuCostTrial
    {
        private int cpuSamples, gpuSamples, severeGpuSamples;
        private double cpuSum, gpuSum;
        private long retryAt;
        private bool preferred;
        private int losses;
        private const int CpuMin = 12, GpuMin = 6;
        public bool CanMeasure(long now) => now >= retryAt;
        public bool TryGpu(long now)
        {
            if (now < retryAt) return false;
            if (retryAt != 0) ResetSamples();
            return cpuSamples >= CpuMin && (gpuSamples < GpuMin || preferred);
        }
        public void Record(long now, bool gpu, double ms)
        {
            if (!double.IsFinite(ms) || ms < 0 || now < retryAt) return;
            ms = Math.Min(250, ms);
            if (retryAt != 0 && now >= retryAt) ResetSamples();
            if (gpu)
            {
                gpuSum += ms; ++gpuSamples;
                // RP92: abandon only an unambiguous losing trial early.
                // A cold outlier on its own cannot trigger this shortcut.
                if (cpuSamples >= CpuMin && ms >= 3 * Math.Max(.01, cpuSum / cpuSamples))
                    ++severeGpuSamples;
                bool earlyLoss = gpuSamples == 3 && severeGpuSamples == 3;
                if (gpuSamples >= GpuMin || earlyLoss)
                {
                    // The prefix is a synchronous transaction; require a margin.
                    preferred = !earlyLoss && gpuSum / gpuSamples + .12 < cpuSum / Math.Max(1, cpuSamples) * .85;
                    if (!preferred)
                    {
                        losses = Math.Min(5, losses + 1);
                        // Large persistent losses should not keep spending a
                        // full six-frame trial every minute on the same viewport.
                        double ratio = (gpuSum / gpuSamples) / Math.Max(.01, cpuSum / Math.Max(1, cpuSamples));
                        retryAt = now + Math.Min(600000, (ratio >= 3 ? 90000 : 45000) * (1 << (losses - 1)));
                    }
                    else { losses = 0; if (gpuSamples >= 120) { ResetSamples(); retryAt = now + 1000; } }
                }
            }
            else if (cpuSamples < CpuMin && now >= retryAt) { cpuSum += ms; ++cpuSamples; }
        }
        public void Reset() { losses = 0; ResetSamples(); }
        private void ResetSamples() { cpuSamples = gpuSamples = severeGpuSamples = 0; cpuSum = gpuSum = 0; preferred = false; retryAt = 0; }
        public string Report(long now) => FormattableString.Invariant(
            $"cpuN={cpuSamples},cpuMs={cpuSum/Math.Max(1,cpuSamples):F3},gpuN={gpuSamples},gpuMs={gpuSum/Math.Max(1,gpuSamples):F3},preferred={preferred},losses={losses},retryMs={Math.Max(0,retryAt-now)}");
    }
}
