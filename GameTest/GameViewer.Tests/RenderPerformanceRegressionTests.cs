using System;
using System.IO;
using Core.Gfx;
using GameViewer.Core.Logic;
using GameViewer.Core.Model3D;

namespace GameViewer.Tests
{
    public static class RenderPerformanceRegressionTests
    {
        public static void GroundWork()
        {
            T.Check(RenderWorkPolicy.SkipHiddenGround(true, true), "hidden prepared pass skips redundant raster");
            T.Check(!RenderWorkPolicy.SkipHiddenGround(true, false), "hidden unprepared pass retains CPU work");
            T.Check(!RenderWorkPolicy.SkipHiddenGround(false, true), "visible rejected pass always retains fallback");
            T.Check(!RenderWorkPolicy.SkipHiddenGround(false, false), "visible no GPU retains fallback");
            T.Near(6, RenderWorkPolicy.GroundUploadMs(true), 0, "loader upload time allowance");
            T.Near(2, RenderWorkPolicy.GroundUploadMs(false, 12), 0, "live budget unchanged");
            T.Near(12, RenderWorkPolicy.GroundUploadMs(true, 100), 0, "warm budget upper bound");
            T.Near(2, RenderWorkPolicy.GroundUploadMs(true, 0), 0, "warm budget lower bound");
            T.Near(6, RenderWorkPolicy.GroundUploadMs(true, double.NaN), 0, "invalid warm budget defaults");
            T.Eq(0, RenderWorkPolicy.GroundRetryMs(true, true, 0), "warming progress retries next paint");
            T.Eq(50, RenderWorkPolicy.GroundRetryMs(false, true, 0), "live progress delay unchanged");
            T.Eq(250, RenderWorkPolicy.GroundRetryMs(true, false, 30), "warm retry capped");
            T.Eq(1000, RenderWorkPolicy.GroundRetryMs(false, false, 30), "live retry capped");
            T.Eq(75, RenderWorkPolicy.GroundRetryMs(false, false, -1), "invalid streak clamped");
        }

        public static void WarmupAndPresentation()
        {
            T.Eq(4, RenderWorkPolicy.GroundWarmupUploads(2, 4), "warm upload count");
            T.Eq(8, RenderWorkPolicy.GroundWarmupUploads(8, 4), "warm does not lower live count");
            T.Eq(16, RenderWorkPolicy.GroundWarmupUploads(2, 99), "warm count cap");
            T.Eq(16L * 1048576, RenderWorkPolicy.GroundWarmupBytes(8L * 1048576, 16), "warm byte budget");
            T.Eq(32L * 1048576, RenderWorkPolicy.GroundWarmupBytes(32L * 1048576, 16), "warm does not lower live bytes");
            T.Eq(64L * 1048576, RenderWorkPolicy.GroundWarmupBytes(8L * 1048576, 999), "warm byte cap");
            T.Eq(0, RenderWorkPolicy.GroundRevealWaitMs(-1), "disabled wait");
            T.Eq(8000, RenderWorkPolicy.GroundRevealWaitMs(90000), "bounded wait");
            T.Check(RenderWorkPolicy.WaitForGpuGround(true, false, 100, 200), "GPU pending bounded wait");
            T.Check(!RenderWorkPolicy.WaitForGpuGround(true, false, 200, 200), "deadline allows fallback");
            T.Check(!RenderWorkPolicy.WaitForGpuGround(true, true, 100, 200), "GPU ready permits reveal");
            T.Check(!RenderWorkPolicy.WaitForGpuGround(false, false, 100, 200), "unsupported GPU does not block reveal");
            T.Check(!RenderWorkPolicy.PromoteGround(true, true, false), "optional miss keeps preview");
            T.Check(RenderWorkPolicy.PromoteGround(true, true, true), "resident full can promote");
            T.Check(RenderWorkPolicy.PromoteGround(false, true, false), "missing preview cannot defer full");
            T.Check(RenderWorkPolicy.PromoteGround(true, false, false), "required full remains required");
            T.Check(RenderWorkPolicy.PromoteGround(true, true, false, true), "timed out promotion returns to required full");
            T.Check(!RenderWorkPolicy.CanUploadGroundRequest(9, 10, true, false), "stale requests not uploaded");
            T.Check(RenderWorkPolicy.CanUploadGroundRequest(10, 10, true, true), "required request allowed");
            T.Check(!RenderWorkPolicy.CanUploadGroundRequest(10, 10, false, true), "required misses precede optional");
            T.Check(RenderWorkPolicy.CanUploadGroundRequest(10, 10, false, false), "optional progress when no required miss");
            T.Check(!RenderWorkPolicy.GroundEvictionEligible(10, 10), "current pass protected");
            T.Check(!RenderWorkPolicy.GroundEvictionEligible(9, 10), "previous pass protected");
            T.Check(RenderWorkPolicy.GroundEvictionEligible(8, 10), "old texture reclaimable");
            T.Eq(0, RenderWorkPolicy.NextOverlaySlot(-1, true), "first overlay slot");
            T.Eq(1, RenderWorkPolicy.NextOverlaySlot(0, true), "next overlay slot");
            T.Eq(0, RenderWorkPolicy.NextOverlaySlot(1, true), "rotate overlay slot");
            T.Eq(0, RenderWorkPolicy.NextOverlaySlot(1, false), "single overlay fallback");
        }

        public static void ActorReadbackAndWorldRuns()
        {
            T.Check(RenderWorkPolicy.CanScanWorldRun(0, 0), "initial scan allowed");
            T.Check(RenderWorkPolicy.CanScanWorldRun(11, 1), "bounded candidate scan");
            T.Check(!RenderWorkPolicy.CanScanWorldRun(12, 0), "candidate cap");
            T.Check(!RenderWorkPolicy.CanScanWorldRun(1, 1.5), "scan time cap");
            T.Check(!RenderWorkPolicy.CanScanWorldRun(1, double.NaN), "invalid scan time");
            T.Check(RenderWorkPolicy.CanAttemptWorldRun(0, false, 0), "first candidate allowed");
            T.Check(RenderWorkPolicy.CanAttemptWorldRun(1, false, 1), "cold candidate permits next run");
            T.Check(!RenderWorkPolicy.CanAttemptWorldRun(1, true, 1), "one committed prefix per frame");
            T.Check(!RenderWorkPolicy.CanAttemptWorldRun(3, false, 1), "retry count bounded");
            T.Check(!RenderWorkPolicy.CanAttemptWorldRun(1, false, 4), "retry time bounded");
            T.Check(!RenderWorkPolicy.CanAttemptWorldRun(1, false, double.NaN), "invalid retry time rejected");
            T.Check(RenderWorkPolicy.AcceptIdleReadback(true, true, 1050, 1030, 1000, true), "compatible idle PBO ready");
            T.Check(!RenderWorkPolicy.AcceptIdleReadback(false, true, 1050, 1030, 1000, true), "attack hit cast movement or yaw invalidates PBO");
            T.Check(!RenderWorkPolicy.AcceptIdleReadback(true, false, 1050, 1030, 1000, true), "resize invalidates PBO");
            T.Check(!RenderWorkPolicy.AcceptIdleReadback(true, true, 1050, 1030, 1000, false), "disable async falls back");
            T.Check(!RenderWorkPolicy.AcceptIdleReadback(true, true, 1029, 1030, 1000, true), "clock rollback rejects PBO");
            T.Check(!RenderWorkPolicy.AcceptIdleReadback(true, true, 1050, 1020, 1030, true), "newer displayed pose wins");
            T.Check(RenderWorkPolicy.AcceptIdleReadback(true, true, 1249, 1030, 1000, true), "idle monster within existing age bound");
            T.Check(!RenderWorkPolicy.AcceptIdleReadback(true, true, 1250, 1030, 1000, true), "idle monster stale at bound");
            T.Check(RenderWorkPolicy.AcceptIdleReadback(true, true, 1065, 1030, 1000, true, 66), "remote idle hero bounded");
            T.Check(!RenderWorkPolicy.AcceptIdleReadback(true, true, 1066, 1030, 1000, true, 66), "remote hero refresh prioritised");
            T.Check(!RenderWorkPolicy.AcceptIdleReadback(true, true, 1050, 1030, long.MinValue, true), "uninitialised bitmap never accepted");
            T.Eq(8, RenderWorkPolicy.ReadbackRowOffset(2, 0), "two-pixel top row offset");
            T.Eq(0, RenderWorkPolicy.ReadbackRowOffset(2, 1), "two-pixel bottom row offset");
            T.Eq(1023 * 1024 * 4, RenderWorkPolicy.ReadbackRowOffset(1024, 0), "largest actor cell row offset");

            T.Check(RenderWorkPolicy.OutsideStaticSprite(-80, 20, 40, 40, 1000, 1000), "fully offscreen static sprite skipped");
            T.Check(!RenderWorkPolicy.OutsideStaticSprite(-50, 20, 40, 40, 1000, 1000), "camera shake guard retains sprite");
            T.Check(!RenderWorkPolicy.OutsideStaticSprite(float.NaN, 0, 40, 40, 1000, 1000), "invalid geometry native fallback");

            T.Check(RenderWorkPolicy.StableTextEligible(15, 1, 0, 0, 1), "translation-only exact text metrics");
            T.Check(!RenderWorkPolicy.StableTextEligible(15, 1.1f, 0, 0, 1), "scaled text native fallback");
            T.Check(!RenderWorkPolicy.StableTextEligible(15, 1, .1f, 0, 1), "rotated text native fallback");
            T.Check(!RenderWorkPolicy.StableTextEligible(161, 1, 0, 0, 1), "long dynamic text not cached");
            T.Check(!RenderWorkPolicy.StableTextEligible(0, 1, 0, 0, 1), "empty native fallback");

            T.Check(RenderWorkPolicy.ExtendWorldRun(0, true, true), "run starts at static object");
            T.Check(!RenderWorkPolicy.ExtendWorldRun(7, false, true), "actor or rail splits painter order");
            T.Check(!RenderWorkPolicy.ExtendWorldRun(7, true, false), "animated or faded object splits run");
            T.Check(!RenderWorkPolicy.ExtendWorldRun(RenderWorkPolicy.MaxWorldRunSprites, true, true), "run length bounded");
            T.Check(!RenderWorkPolicy.CommitWorldRun(5, 250000, 1000, 1000, true), "small run GDI");
            T.Check(!RenderWorkPolicy.CommitWorldRun(6, 249999, 1000, 1000, true), "small coverage GDI");
            T.Check(!RenderWorkPolicy.CommitWorldRun(6, 250000, 1000, 1000, false), "one cache miss rejects whole run");
            T.Check(RenderWorkPolicy.CommitWorldRun(6, 250000, 1000, 1000, true), "contiguous resident run accepted");
            T.Check(!RenderWorkPolicy.CommitWorldRun(6, double.NaN, 1000, 1000, true), "invalid coverage rejected");
            T.Check(!RenderWorkPolicy.CommitWorldRun(64, 8000000, 3840, 2160, true), "large extra composition bounded");
        }

        public static void ContinuityAndPacing()
        {
            T.Check(RenderWorkPolicy.UseGpuPreview(true, true, false, true, false), "resident LOD covers pending full");
            T.Check(!RenderWorkPolicy.UseGpuPreview(true, true, false, true, true), "overdue full must progress");
            T.Check(!RenderWorkPolicy.UseGpuPreview(true, false, true, false, false), "resident full beats missing preview");
            T.Check(!RenderWorkPolicy.UseGpuPreview(true, true, true, true, false), "scheduled resident full wins");
            T.Check(!RenderWorkPolicy.UseGpuPreview(false, false, false, true, false), "no invented substitute");
            T.Check(RenderWorkPolicy.UseGpuPreview(true, true, true, false, false), "unscheduled upgrade preserves LOD");
            T.Near(11, RenderWorkPolicy.DirectionalLead(40, 20), .001, "movement lead");
            T.Near(40, RenderWorkPolicy.DirectionalLead(40, 200), .001, "lead capped");
            T.Near(0, RenderWorkPolicy.DirectionalLead(40, float.NaN), 0, "invalid lead");
            T.Check(RenderWorkPolicy.GroundChunkFitsUpload(12L * 1048576, 8L * 1048576, true), "required oversize can progress");
            T.Check(!RenderWorkPolicy.GroundChunkFitsUpload(12L * 1048576, 8L * 1048576, false), "optional cannot overrun cap");
            T.Check(!RenderWorkPolicy.GroundChunkFitsUpload(17L * 1048576, 8L * 1048576, true), "oversize exception bounded");
            T.Eq(0, RenderWorkPolicy.LiveTextureRetryMs(true, 5), "upload progress retries immediately");
            T.Eq(250, RenderWorkPolicy.LiveTextureRetryMs(false, 100), "live stall bounded");
            T.Check(RenderWorkPolicy.DeferCompatibleIdle(true, true, 1050, 1000, 66), "bounded remote idle reuse");
            T.Check(!RenderWorkPolicy.DeferCompatibleIdle(false, true, 1050, 1000, 66), "changed action never deferred by idle rule");
            T.Check(!RenderWorkPolicy.DeferCompatibleIdle(true, true, 1066, 1000, 66), "remote age limit");
            T.Check(!RenderWorkPolicy.DeferCompatibleIdle(true, false, 1050, 1000, 66), "no async deferral when disabled");
            T.Near(116, RenderWorkPolicy.NextFrameDeadline(100, 102, 16), 0, "on-time phase preserved");
            T.Near(128, RenderWorkPolicy.NextFrameDeadline(100, 112, 16), 0, "late phase rebases instead of burst");
            T.Near(151, RenderWorkPolicy.NextFrameDeadline(100, 135, 16), 0, "missed deadline rebases");
        }

        public static void SharedCompositionAndReuse()
        {
            T.Check(!RenderWorkPolicy.UseGpuPreview(true, false, false, true, false), "missing LOD never masks required full");
            T.Check(RenderWorkPolicy.UseGpuPreview(true, true, false, true, false), "resident LOD survives pending promotion");
            T.Check(RenderWorkPolicy.UseGpuPreview(true, false, false, false, false), "unscheduled cold chunk warms preview first");
            T.Check(RenderWorkPolicy.DirectActorPixelMatch(16, 24, 128, 128, 128), "unit pixel mapping");
            T.Check(!RenderWorkPolicy.DirectActorPixelMatch(16.5f, 24, 128, 128, 128), "fractional position falls back");
            T.Check(!RenderWorkPolicy.DirectActorPixelMatch(16, 24, 127, 128, 128), "scaled actor falls back");
            T.Check(!RenderWorkPolicy.DirectActorPixelMatch(float.NaN, 24, 128, 128, 128), "nonfinite actor falls back");
            T.Check(!RenderWorkPolicy.DirectActorPixelMatch(16, 24, 0, 0, 0), "empty actor falls back");
            T.Check(RenderWorkPolicy.ExtendWorldRun(64, true, true), "extended contiguous run");
            T.Check(!RenderWorkPolicy.ExtendWorldRun(96, true, true), "extended run cap");
            T.Check(RenderWorkPolicy.CommitWorldRun(96, 250000, 1000, 1000, true), "extended resident transaction");
            T.Check(!RenderWorkPolicy.CommitWorldRun(97, 250000, 1000, 1000, true), "over cap rejected");
            T.Check(RenderWorkPolicy.CanWarmWorldRun(3, 1000, 1000, 1000, 0), "small visible run may warm");
            T.Check(!RenderWorkPolicy.CanWarmWorldRun(3, 1000, 1000, 1000, 1), "one warm-only run per frame");
            T.Check(!RenderWorkPolicy.CanWarmWorldRun(6, 250000, 1000, 1000, 0), "eligible run not warm-only");
            T.Check(!RenderWorkPolicy.CanWarmWorldRun(3, 0, 1000, 1000, 0), "invisible run not warmed");
            T.Check(RenderWorkPolicy.CommitWorldRun(16, 150000, 1000, 1000, true), "larger run amortizes prefix");
            T.Check(!RenderWorkPolicy.CommitWorldRun(15, 150000, 1000, 1000, true), "short run retains coverage threshold");
            T.Check(!RenderWorkPolicy.CommitWorldRun(16, 149999, 1000, 1000, true), "larger run coverage floor");
            T.Check(!RenderWorkPolicy.CommitWorldRun(16, 150000, 1000, 1000, false), "expanded run still requires readiness");
            T.Eq(65536, RenderWorkPolicy.PboCapacity(32768, 4194304), "small reusable allocation");
            T.Eq(524288, RenderWorkPolicy.PboCapacity(300000, 4194304), "bucketed allocation");
            T.Eq(4194304, RenderWorkPolicy.PboCapacity(4194304, 4194304), "slot cap");
            T.Eq(0, RenderWorkPolicy.PboCapacity(4194305, 4194304), "oversized allocation rejected");
            T.Eq(0, RenderWorkPolicy.PboCapacity(0, 4194304), "invalid request rejected");
            T.Check(RenderWorkPolicy.PreferPboSlot(262144, 524288, 131072), "smallest fitting slot");
            T.Check(!RenderWorkPolicy.PreferPboSlot(524288, 262144, 131072), "avoid larger fitting slot");
            T.Check(RenderWorkPolicy.PreferPboSlot(262144, 65536, 131072), "resized slot not needed");
            T.Check(RenderWorkPolicy.PreferPboSlot(65536, 0, 131072), "prefer larger undersized slot");
            T.Check(!RenderWorkPolicy.PreferPboSlot(0, 262144, 131072), "keep existing storage");
        }

        public static void HybridRecovery()
        {
            T.Check(RenderWorkPolicy.GroundRecoveryFits(1024, 1024, 0, 0, 0, false), "one full screen-clipped scratch fits");
            T.Check(!RenderWorkPolicy.GroundRecoveryFits(1025, 64, 0, 0, 0, true), "oversize scratch rejected");
            T.Check(!RenderWorkPolicy.GroundRecoveryFits(0, 64, 0, 0, 0, true), "empty clipped chunk rejected");
            T.Check(RenderWorkPolicy.GroundRecoveryFits(128, 128, 7, 0, 5.99, false), "last live recovery fits");
            T.Check(!RenderWorkPolicy.GroundRecoveryFits(128, 128, 8, 0, 0, false), "live recovery count bounded");
            T.Check(RenderWorkPolicy.GroundRecoveryFits(128, 128, 15, 0, 11.99, true), "warm recovery fits");
            T.Check(!RenderWorkPolicy.GroundRecoveryFits(128, 128, 16, 0, 0, true), "warm recovery count bounded");
            T.Check(!RenderWorkPolicy.GroundRecoveryFits(1, 1, 1, 4194304, 0, false), "live byte budget bounded");
            T.Check(RenderWorkPolicy.GroundRecoveryFits(1024, 1024, 1, 4194304, 0, true), "warm byte budget 8 MiB");
            T.Check(!RenderWorkPolicy.GroundRecoveryFits(1, 1, 1, 0, 6, false), "live elapsed soft cap");
            T.Check(!RenderWorkPolicy.GroundRecoveryFits(1, 1, 1, 0, 12, true), "warm elapsed soft cap");
            T.Check(!RenderWorkPolicy.GroundRecoveryFits(1, 1, 0, 0, double.NaN, true), "invalid elapsed rejected");
            T.Check(!RenderWorkPolicy.GroundRecoveryFits(1, 1, 0, -1, 0, true), "invalid bytes rejected");
            T.Check(RenderWorkPolicy.GroundRecoverySourceCopyAligned(-8, 16, 64, 64), "integer clipped source copy");
            T.Check(!RenderWorkPolicy.GroundRecoverySourceCopyAligned(.5f, 16, 64, 64), "fractional source copy rejected");
            T.Check(!RenderWorkPolicy.GroundRecoverySourceCopyAligned(0, 16, 0, 64), "empty source copy rejected");
            T.Eq(1500, RenderWorkPolicy.HybridRevealWaitMs(8000, true), "hybrid bounded optional reveal");
            T.Eq(8000, RenderWorkPolicy.HybridRevealWaitMs(8000, false), "opt out preserves prior reveal");
            T.Eq(500, RenderWorkPolicy.HybridRevealWaitMs(500, true), "honor shorter configured deadline");
            T.Eq(0, RenderWorkPolicy.HybridRevealWaitMs(-1, true), "disabled deadline");
            T.Check(RenderWorkPolicy.UiScratchEligible(256, 256), "bounded reusable UI bitmaps");
            T.Check(!RenderWorkPolicy.UiScratchEligible(257, 256), "large UI bitmap not retained");
            T.Check(!RenderWorkPolicy.UiScratchEligible(0, 256), "empty UI bitmap rejected");
        }

        public static void ExactPose()
        {
            var model = GltfModel.Parse(Model3DTests.BuildGltf(new[] { "Idle", "Walk", "Run", "Sword_Attack", "HitReact", "Death" }), u => throw new IOException(u));
            var anim = new MonsterAnimState(model);
            var palette = new float[model.PaletteCount * 16];
            var input = new AnimInput { NowMs = 1000, Walking = true, Running = true, Walked = 2.4,
                AttackStartMs = -100000, HitStartMs = -100000, AttackMs = 520 };
            T.Eq(AnimRole.Run, anim.Update(ref input, palette), "run chosen");
            T.Check(!anim.RepeatedExactPose, "initial pose not reused");
            var first = (float[])palette.Clone();
            input.NowMs += 40;
            anim.Update(ref input, palette);
            T.Check(anim.RepeatedExactPose, "frozen travel exact repeat");
            for (int i = 0; i < palette.Length; ++i) T.Near(first[i], palette[i], 0, "exact palette value");
            input.NowMs += 40; input.Walked += .2;
            anim.Update(ref input, palette);
            T.Check(!anim.RepeatedExactPose, "changed gait phase not reused");
            input.AttackStartMs = input.NowMs; input.AttackSequence = 1;
            T.Eq(AnimRole.Attack, anim.Update(ref input, palette), "attack still wins");
            T.Check(!anim.RepeatedExactPose, "attack transition not reused");
            input.NowMs += 20; input.HitStartMs = input.NowMs; input.HeavyHit = true;
            T.Eq(AnimRole.Hit, anim.Update(ref input, palette), "heavy hit still interrupts visually");
            T.Check(!anim.RepeatedExactPose, "hit transition not reused");
            input.NowMs += 200; input.DeadAtMs = input.NowMs; input.Dead = true;
            T.Eq(AnimRole.Death, anim.Update(ref input, palette), "death still wins");
            T.Check(!anim.RepeatedExactPose, "death transition not reused");
            input.NowMs += 2000;
            anim.Update(ref input, palette);
            input.NowMs += 50;
            anim.Update(ref input, palette);
            T.Check(anim.RepeatedExactPose, "settled death exact pose repeat");
        }
    }
}
