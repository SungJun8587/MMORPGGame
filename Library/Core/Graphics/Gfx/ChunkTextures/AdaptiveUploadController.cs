using System;

namespace Core.Gfx.ChunkTextures;

// Render-thread owned. Observe one completed frame, then use Budget for the next.
public sealed class AdaptiveUploadController
{
    private readonly ChunkUploadBudget _min, _max;
    private readonly double _target, _alpha;
    private int _healthy;
    private bool _sampled;
    public double FrameEmaMilliseconds { get; private set; }
    public ChunkUploadBudget Budget { get; private set; }

    public AdaptiveUploadController(
        ChunkUploadBudget? minimum = null, ChunkUploadBudget? maximum = null,
        double targetFps = 60, double alpha = 0.2)
    {
        _min = minimum ?? new ChunkUploadBudget(1024L * 1024, 1, 0.5);
        _max = maximum ?? ChunkUploadBudget.Default;
        Validate(_min); Validate(_max);
        if (_min.MaxBytes > _max.MaxBytes || _min.MaxUploads > _max.MaxUploads ||
            _min.MaxMilliseconds > _max.MaxMilliseconds || _min.MaxChecks > _max.MaxChecks)
            throw new ArgumentException("Minimum exceeds maximum.");
        if (!double.IsFinite(targetFps) || targetFps < 1 || targetFps > 1000)
            throw new ArgumentOutOfRangeException(nameof(targetFps));
        if (!double.IsFinite(alpha) || alpha <= 0 || alpha > 1)
            throw new ArgumentOutOfRangeException(nameof(alpha));
        _target = 1000 / targetFps;
        _alpha = alpha;
        Budget = _max;
    }

    private static void Validate(ChunkUploadBudget b)
    {
        if (b.MaxBytes < 0 || b.MaxUploads < 0 || b.MaxChecks < 0 ||
            !double.IsFinite(b.MaxMilliseconds) || b.MaxMilliseconds < 0)
            throw new ArgumentOutOfRangeException(nameof(b));
    }

    public void Reset()
    {
        _sampled = false;
        _healthy = 0;
        FrameEmaMilliseconds = 0;
        Budget = _max;
    }

    // frameMilliseconds includes upload CPU time; do not add Pump time again.
    // pending indicates remaining demand, not necessarily CPU-ready work.
    public ChunkUploadBudget Observe(double frameMilliseconds, int pending)
    {
        if (!double.IsFinite(frameMilliseconds) || frameMilliseconds <= 0)
            throw new ArgumentOutOfRangeException(nameof(frameMilliseconds));
        if (pending < 0) throw new ArgumentOutOfRangeException(nameof(pending));
        FrameEmaMilliseconds = _sampled
            ? FrameEmaMilliseconds + _alpha * (frameMilliseconds - FrameEmaMilliseconds)
            : frameMilliseconds;
        _sampled = true;
        var b = Budget;
        if (frameMilliseconds >= _target * 1.5 || FrameEmaMilliseconds > _target * 1.05)
        {
            _healthy = 0;
            Budget = new(Math.Max(_min.MaxBytes, b.MaxBytes / 2),
                Math.Max(_min.MaxUploads, b.MaxUploads / 2),
                Math.Max(_min.MaxMilliseconds, b.MaxMilliseconds * 0.5),
                b.MaxChecks);
        }
        else if (pending > 0 && frameMilliseconds < _target * 0.9 &&
                 FrameEmaMilliseconds < _target * 0.9)
        {
            if (++_healthy >= 8)
            {
                _healthy = 0;
                // Add at most the remaining headroom, avoiding integer overflow.
                Budget = new(b.MaxBytes + Math.Min(_max.MaxBytes - b.MaxBytes, 1024L * 1024),
                    b.MaxUploads + Math.Min(_max.MaxUploads - b.MaxUploads, 1),
                    b.MaxMilliseconds + Math.Min(_max.MaxMilliseconds - b.MaxMilliseconds, 0.25),
                    b.MaxChecks);
            }
        }
        else _healthy = 0;
        return Budget;
    }
}
