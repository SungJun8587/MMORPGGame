using System;

namespace GameViewer.Core.Logic
{
    // Rendering only. No simulation clock, movement speed or attack timing changes.
    public static class RenderWorkPolicy
    {
        public static bool SkipHiddenGround(bool hidden, bool prepared) => hidden && prepared;
        public static double GroundUploadMs(bool hidden, double warmupMs = 6.0) =>
            hidden ? (double.IsFinite(warmupMs) ? Math.Clamp(warmupMs, 2.0, 12.0) : 6.0) : 2.0;
        public static int GroundWarmupUploads(int live, int configured) =>
            Math.Max(Math.Clamp(live, 1, 16), Math.Clamp(configured, 1, 16));
        public static long GroundWarmupBytes(long liveBytes, int configuredMiB) =>
            Math.Max(liveBytes, Math.Clamp(configuredMiB, 4, 64) * 1048576L);
        // RP91: a cold visible chunk can arrive several seconds after reveal.
        public static bool GroundRecoveryWindow(bool shown, long now, long revealedAt) =>
            shown && revealedAt != 0 && now >= revealedAt && now - revealedAt < 12000;
        public static bool CanReplayGround(bool eligible, bool prepared, bool textureRejected,
            uint glError, int requiredUploaded, bool requiredPending, double elapsedMs) =>
            eligible && prepared && textureRejected && glError == 0 && requiredUploaded > 0 &&
            !requiredPending && double.IsFinite(elapsedMs) && elapsedMs >= 0 && elapsedMs <= 8.0;
        public static int GroundRevealWaitMs(int configured) => Math.Clamp(configured, 0, 8000);
        public static bool WaitForGpuGround(bool eligible, bool ready, long now, long deadline) =>
            eligible && !ready && now < deadline;
        // A prewarm miss must not replace a currently drawable preview.
        public static bool PromoteGround(bool hasPreview, bool optional, bool fullResident, bool delayExpired = false) =>
            !hasPreview || !optional || fullResident || delayExpired;
        public static bool CanUploadGroundRequest(long requestedPass, long currentPass,
            bool required, bool requiredOutstanding) =>
            requestedPass == currentPass && (required || !requiredOutstanding);
        public static bool GroundEvictionEligible(long lastUsedPass, long currentPass) =>
            lastUsedPass < currentPass - 1;
        public static int NextOverlaySlot(int previous, bool useRing) =>
            useRing ? (previous == 0 ? 1 : 0) : 0;
        public static bool AcceptIdleReadback(bool compatible, bool sameCell, long now,
            long submitted, long displayed, bool enabled, int maximumAgeMs = 250) =>
            enabled && compatible && sameCell && now >= submitted && submitted >= displayed &&
            now >= displayed && (ulong)now - (ulong)displayed < (ulong)Math.Clamp(maximumAgeMs, 1, 250);

        public static bool AcceptCompletedIdleReadback(bool compatible, bool sameCell, long now,
            long submitted, long displayed, bool enabled, int maximumAgeMs = 250) =>
            enabled && compatible && sameCell && now >= submitted && submitted >= displayed &&
            (ulong)now - (ulong)submitted < (ulong)Math.Clamp(maximumAgeMs, 1, 250);

        public static int ReadbackRowOffset(int cell, int y) =>
            checked((cell - 1 - y) * cell * 4);

        public const int MaxWorldRunSprites = 96;
        public const int MaxWorldRunAttempts = 3;
        public const int MaxWorldRunCandidates = 12;
        public const double WorldRunScanBudgetMs = 1.5;
        public static bool CanScanWorldRun(int candidates, double scanMs) =>
            candidates >= 0 && candidates < MaxWorldRunCandidates &&
            double.IsFinite(scanMs) && scanMs >= 0 &&
            (candidates == 0 || scanMs < WorldRunScanBudgetMs);
        public const double WorldRunRetryBudgetMs = 4.0;
        public static bool CanAttemptWorldRun(int attempts, bool committed, double elapsedMs) =>
            !committed && attempts >= 0 && attempts < MaxWorldRunAttempts &&
            double.IsFinite(elapsedMs) && elapsedMs >= 0 &&
            (attempts == 0 || elapsedMs < WorldRunRetryBudgetMs);
        // Exact pixel mapping only for the borrowed resolved actor texture.
        // Any tint, non-unit transform, fractional destination or filtering
        // difference stays on the original painter.
        public static bool DirectActorPixelMatch(float x, float y, float w, float h, int cell) =>
            cell > 0 && float.IsFinite(x) && float.IsFinite(y) &&
            w == cell && h == cell && x == MathF.Round(x) && y == MathF.Round(y);
        public static int PboCapacity(int required, int ceiling)
        {
            if (required <= 0 || required > ceiling) return 0;
            int size = Math.Min(65536, ceiling);
            while (size < required) size = (int)Math.Min((long)size * 2, ceiling);
            return size;
        }
        public static bool PreferPboSlot(int candidateCapacity, int bestCapacity, int required) =>
            bestCapacity < 0 || (candidateCapacity >= required
                ? bestCapacity < required || candidateCapacity < bestCapacity
                : bestCapacity < required && candidateCapacity > bestCapacity);

        public static bool ExtendWorldRun(int count, bool isObject, bool eligible) =>
            count >= 0 && count < MaxWorldRunSprites && isObject && eligible;

        // Only commit a contiguous, sufficiently large object run. A rejected
        // transaction leaves the entire original painter path authoritative.
        public static bool CommitWorldRun(int count, double pixels, int width, int height, bool allResident) =>
            allResident && count >= 6 && count <= MaxWorldRunSprites && width > 0 && height > 0 &&
            (long)width * height <= 4194304 && double.IsFinite(pixels) &&
            // Larger runs amortize the prefix composition over more draw calls.
            pixels >= (double)width * height * (count >= 16 ? .15 : .25);

        public static bool CanWarmWorldRun(int count, double pixels, int width, int height, int warmed) =>
            warmed == 0 && count >= 3 && count <= MaxWorldRunSprites &&
            width > 0 && height > 0 && (long)width * height <= 4194304 &&
            double.IsFinite(pixels) && pixels > 0 &&
            !CommitWorldRun(count, pixels, width, height, true);

        // Camera shake is clamped to 12px. Retain additional sampling guard
        // pixels; non-finite or reversed rectangles stay on the original path.
        public static bool OutsideStaticSprite(float x, float y, float w, float h, int width, int height) =>
            float.IsFinite(x) && float.IsFinite(y) && float.IsFinite(w) && float.IsFinite(h) &&
            w > 0 && h > 0 && width > 0 && height > 0 &&
            (x + (double)w < -16 || y + (double)h < -16 || x > width + 16.0 || y > height + 16.0);

        public static bool StableTextEligible(int length, float m11, float m12, float m21, float m22) =>
            length > 0 && length <= 160 && m11 == 1f && m12 == 0f && m21 == 0f && m22 == 1f;

        // Use a resident authored LOD, never a blank chunk. Full resolution
        // wins when scheduled, already presented, or the preview is absent.
        public static bool UseGpuPreview(bool previewAvailable, bool previewResident,
            bool fullResident, bool fullPreferred, bool overdue) =>
            previewAvailable && (fullResident ? !fullPreferred && previewResident :
                !overdue && (previewResident || !fullPreferred));

        // Pixel-aligned, screen-clipped recovery preserves authored ordering and
        // never blanks coverage. Limit transient CPU work independently of cache.
        public static bool GroundRecoveryFits(int width, int height, int count, long bytes, double elapsedMs, bool warming)
        {
            if (width <= 0 || height <= 0 || width > 1024 || height > 1024 ||
                count < 0 || bytes < 0 || !double.IsFinite(elapsedMs) || elapsedMs < 0) return false;
            long next = (long)width * height * 4;
            return count < (warming ? 16 : 8) && bytes <= (warming ? 8L : 4L) * 1048576 - next &&
                (count == 0 || elapsedMs < (warming ? 12.0 : 6.0));
        }
        public static bool GroundRecoverySourceCopyAligned(float x, float y, float w, float h) =>
            float.IsFinite(x) && float.IsFinite(y) && float.IsFinite(w) && float.IsFinite(h) && w > 0 && h > 0 &&
            x == MathF.Round(x) && y == MathF.Round(y) && w == MathF.Round(w) && h == MathF.Round(h);

        // Hybrid-ready coverage gets a shorter optional GPU-only reveal window.
        public static int HybridRevealWaitMs(int configured, bool hybrid) =>
            hybrid ? Math.Min(GroundRevealWaitMs(configured), 1500) : GroundRevealWaitMs(configured);

        public static bool UiScratchEligible(int width, int height) => width > 0 && height > 0 && width <= 256 && height <= 256;

        public static float DirectionalLead(float margin, float speed)
        {
            if (!float.IsFinite(margin) || !float.IsFinite(speed) || margin <= 0 || speed <= 0) return 0;
            return Math.Min(margin, speed * 1.0f);
        }

        // One mandatory oversized chunk can pass the normal soft byte cap.
        // Optional work cannot use this exception or displace visible coverage.
        public static bool GroundChunkFitsUpload(long bytes, long budget, bool required) =>
            bytes > 0 && budget > 0 && bytes <= (required ? Math.Max(budget, 16L * 1048576) : budget);

        public static int LiveTextureRetryMs(bool advanced, int stalled) =>
            advanced ? 0 : Math.Min(200, 25 + 25 * Math.Clamp(stalled, 0, 30));

        // Reuse only recent, still-identical idle remote pixels. No local,
        // selected, moving, casting, hit or attacking actors qualify.
        public static bool DeferCompatibleIdle(bool compatible, bool inFlight, long now, long displayed, int maxAge) =>
            compatible && inFlight && now >= displayed &&
            (ulong)now - (ulong)displayed < (ulong)Math.Clamp(maxAge, 1, 250);

        public static double NextFrameDeadline(double prior, double now, double period) =>
            !double.IsFinite(prior) || now - prior >= period ? now + period :
            Math.Max(prior + period, now + period * .95);

        // RP119: a BeginInvoke may sit in the UI message queue. Anchor the
        // next deadline to the actual dispatch start (not the posted timestamp)
        // so recovering from a queue stall cannot produce a catch-up burst.
        // Retain the original 5% phase tolerance for ordinary scheduler jitter.
        public static double AnchorFrameDeadline(double next, long queued, long started, double period) =>
            started < queued || !double.IsFinite(period) || period <= 0
                ? next : Math.Max(next, started + period * .95);

        public static int GroundRetryMs(bool hidden, bool progressed, int stalled)
        {
            stalled = Math.Clamp(stalled, 0, 30);
            if (progressed) return hidden ? 0 : 50;
            return Math.Min(hidden ? 250 : 1000, 75 + 75 * stalled);
        }
    }
}
