//***************************************************************************
// MonsterGl.cs : 몬스터와 영웅을 OpenGL 로 실시간 3D 렌더한다(스킨 메시 + 뼈에 붙은 무기/장비 메시 glTF, 뼈대 애니메이션, GPU 스키닝).
//   흐름: 캐릭터 한 마리마다 정사각형 칸에 그려(4배 다중표본 FBO -> 해상 FBO -> glReadPixels) 비트맵으로 돌려준다.
//         호출하는 쪽(CreatureRenderer)이 그 비트맵을 기존 이미지 시트와 똑같이 y 순서대로 GDI+/Skia 화면에 찍으므로 영웅/이펙트/UI 와의 겹침 순서가 그대로다.
//   - 모델은 첫 요청 때 백그라운드 스레드에서 읽고(glTF 파싱), 끝나면 UI 스레드에서 GL 로 올린다. 그동안과 GL 을 쓸 수 없을 때는 null 을 돌려줘서 기존 이미지 시트로 그려진다.
//   - 개체마다 애니메이션 상태/방향(부드럽게 돌아봄)/마지막 그림을 쥔다. 33ms 마다 다시 그리고 그 사이는 마지막 그림을 쓴다. 한 프레임에 그리는 수는 제한한다.
//   - 칸 크기는 화면에 찍히는 크기에 맞춰 정해져(16 단위, 64..512) 늘려 찍어 흐려지지 않는다.
//   GL 은 UI 스레드에서만 쓴다. 실패하면 원인을 ForestGL.log 에 남기고 이후는 계속 null(기존 그림)이다.
//***************************************************************************
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using GameViewer.Core.Logic;
using GameViewer.Core.Model3D;
using GameViewer.Core.World;
using Core.Gfx;

namespace GameViewer.App.Forest
{
    internal static partial class MonsterGl
    {
        private const int MaxCell = 1024, MinCell = 64, FrameMs = 33, MaxPerFrame = 24, KeepMs = 4000;
        private const float TurnRate = 14f;                  // 돌아보는 속도(rad/s)

        // Opt-in until texture maps and visual regression tests are complete.
        public static bool PbrEnabled = GameViewer.Core.Config.EngineConfig.Current.Graphics.EnablePbr;
        private static int _enhance, _weaponTier;
        private static int _pbr, _base, _hasBase, _metal, _rough, _emissive, _cutoff;
        private static int _normalMap, _mrMap, _aoMap, _emissiveMap;
        private static int _hasNormal, _hasMr, _hasAo, _hasEmissive, _normalScale, _aoStrength;
        private enum Stage { Idle, Initializing, Ready, Failed }
        private enum MState { Loading, Parsed, Uploaded, Failed }

        private sealed class GpuModel
        {
            public volatile MState State = MState.Loading;
            public GltfModel M;
            public uint Vao, Vbo, Ibo; public uint[] Tex;         // 텍스처는 이미지마다(몸/무기 ...)
            public int Indices;
            public float Hm;                                // 서 있는 높이(모델 단위)
            public float[] Palette;
            public float[] PendingVertices;
            public int NextTexture;
            public long GpuBytes, LastUsed;
            public WeaponTrailProbe WeaponProbe;
            public float ContactPhase, AlternateContactPhase;
        }

        private sealed class Inst
        {
            public GpuModel Model; public MonsterAnimState Anim;
            public float Yaw; public bool YawSet; public long LastCall = long.MinValue, Stamp = long.MinValue, Touched;
            public Bitmap Bmp; public bool Hurt; public int Enhance, WeaponTier; public bool Pbr; public bool Dead; public long DeathStamp; public long AttackStamp, CastStamp, HitStamp; public bool Casting, Walking; public bool IdleLod;
            public bool Running; public uint AttackSequence;
            public bool SynchronousPose; public float RenderedYaw, RenderedGain;
            // RP115: direct owner-to-slot link, no per-owner linear scan.
            public AsyncSlot PendingReadback;
            public long AsyncLastExpiry = long.MinValue, AsyncCooldownStart = long.MinValue;
            public long WeaponStamp = long.MinValue; public uint WeaponSequence; public PointF WeaponA, WeaponB;
        }

        /// <summary>false 로 두면 몬스터 3D 를 쓰지 않는다(--no-3d, 환경변수 GAMEVIEWER_NO3D / GAMEVIEWER_NO3DMONSTER).</summary>
        public static bool Enabled = GameViewer.Core.Config.EngineConfig.Current.Graphics.Enable3DMonster && GameViewer.Core.Config.EngineConfig.Current.Graphics.Enable3D;

        /// <summary>로딩 화면에서 부른다: 첫 그리기 때 일어나는 GL 초기화(컨텍스트, 셰이더, 프레임버퍼)를 미리 해 둔다.</summary>
        public static void Warm()
        {
            if (_shutdown || !Enabled || _stage == Stage.Ready || _stage == Stage.Failed) return;
            try { AdvanceInit(); }
            catch (Exception ex) { Fail("GL 초기화 실패", ex); }
        }

        // UI-thread frame scope: only resources actually requested by the scene count.
        internal static bool FrameResourcesPending { get; private set; }
        internal static void BeginResourceFrame() { FrameResourcesPending = false; }
        internal static long UploadSteps { get; private set; }
        internal static double UploadMilliseconds { get; private set; }
        private static double _lastUploadMs;
        private static void MeasureUpload(Action upload)
        {
            long start = System.Diagnostics.Stopwatch.GetTimestamp();
            try { upload(); }
            finally {
                ++UploadSteps;
                _lastUploadMs = (System.Diagnostics.Stopwatch.GetTimestamp() - start) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                UploadMilliseconds += _lastUploadMs;
            }
        }

        public static string Status { get; private set; }
        public static bool IsReady { get { return _stage == Stage.Ready; } }
        /// <summary>마지막으로 그린 개체 수(진단용).</summary>
        public static int DrawnLastFrame { get; private set; }

        private static Stage _stage = Stage.Idle;
        private static volatile bool _shutdown;
        private static GlContext _ctx;
        // Separate optional presentation from 3D model readiness. The only
        // shared texture is a dedicated snapshot; the authoritative resolve FBO
        // is never lent to the consumer. An uncertain fence retires the snapshot.
        private static uint _directSnapshot;
        private static bool _directActorQuarantined;
        internal static long DirectSnapshotCopies { get; private set; }
        internal static long DirectSnapshotFaults { get; private set; }
        internal static bool DirectActorPresentationAvailable => !_directActorQuarantined &&
            !_shutdown && Enabled && _stage == Stage.Ready && _ctx != null && _ctx.IsCreated;
        internal static string RenderState => _stage.ToString();
        internal static GlContext ShareSource => _ctx != null && _ctx.IsCreated && !_shutdown ? _ctx : null;
        private static GameViewer.App.Render.GpuTextureDomain _textureDomain;
        internal static GameViewer.App.Render.GpuTextureDomain TextureDomain => _textureDomain;
        internal static bool SharesZone(GlContext source) => _ctx != null && _ctx.SharesObjectsWith(source);
        private static uint _prog, _msFbo, _msColor, _msDepth, _resFbo, _resTex, _resDepth;
        private static int _uBones, _uMvp, _uRot, _uTex, _uFlash, _uGain, _uHero, _samples;
        /// <summary>영웅 밝기 배율(1 = 몬스터와 같음). 영웅 모델 텍스처가 어두워 조금 올려 둔다.</summary>
        public static float HeroGain = 1.15f;
        private static readonly Dictionary<string, GpuModel> Models = new Dictionary<string, GpuModel>();
        private static readonly Dictionary<ulong, Inst> Insts = new Dictionary<ulong, Inst>();
        private static readonly Dictionary<int, Stack<Bitmap>> Spare = new Dictionary<int, Stack<Bitmap>>();
        private const int SparePerSize = 4;
        public static long BitmapPoolHits { get; private set; }
        public static long BitmapPoolMisses { get; private set; }
        public static long BitmapPoolDrops { get; private set; }
        public static long BitmapPoolBytes => _spareBytes;
        private const long SpareLimitBytes = 16L * 1024 * 1024;
        private static long _spareBytes;
        // One pinned readback buffer for the UI-thread renderer; no per-draw GCHandle.
        private static readonly byte[] _px = GC.AllocateUninitializedArray<byte>(MaxCell * MaxCell * 4, pinned: true);
        private static readonly List<ulong> SweepIds = new List<ulong>();
        private static readonly HashSet<GpuModel> ActiveModels = new HashSet<GpuModel>();
        private static readonly List<KeyValuePair<string, GpuModel>> TrimCandidates = new List<KeyValuePair<string, GpuModel>>();
        private const int MaxModelEvictionsPerSweep = 1;
        public static long ModelCacheEvictions { get; private set; }
        public static long ObservedModelGpuBytes { get; private set; }
        public static double ModelTrimMilliseconds { get; private set; }
        public static long ReadbackBytes { get; private set; }
        public static long ReadbackCalls { get; private set; }
        public static long ReadbackBudgetDeferrals { get; private set; }
        private static long _frameReadbackBytes;
        public static double ReadbackMilliseconds { get; private set; }
        public static double ReadbackCopyMilliseconds { get; private set; }
        public static double ResolveMilliseconds { get; private set; }
        public static long CacheHits { get; private set; }
        public static long ExactPoseBitmapHits { get; private set; }
        public static long IdleLodCacheHits { get; private set; }
        public static long BudgetDeferrals { get; private set; }
        public static long MonsterRefreshes { get; private set; }
        public static long IdleReserveDeferrals { get; private set; }
        public static double MonsterRenderMilliseconds { get; private set; }
        public static double AdaptiveRefreshMilliseconds => _intervalMs;
        private static readonly float[] _mvp = new float[16], _rot = new float[16];
        private static long _frameNow = long.MinValue, _sweepAt; private static int _budget, _drawn;
        private static bool _errLogged;
        private static long _lastUploadTick;
        private static bool TryUploadSlot()
        {
            long tick = System.Diagnostics.Stopwatch.GetTimestamp();
            if (_lastUploadTick != 0 && tick - _lastUploadTick < System.Diagnostics.Stopwatch.Frequency * Math.Clamp(_lastUploadMs * 2.0, 1000.0 / 60.0, 100.0) / 1000.0) return false;
            _lastUploadTick = tick; return true;
        }
        // 프레임당 GL 시간 예산: 개체마다 33ms 마다 다시 그리면 몬스터가 많을 때 프레임이 그것만으로 20~30ms 가 된다(칸마다 glReadPixels 로 GPU 를 기다림).
        // 지난 프레임에 쓴 시간에 따라 다시 그리는 간격을 늘렸다 줄이고, 한 프레임에 쓸 수 있는 시간에도 상한을 둔다. 아직 그림이 없는 개체는 예산과 무관하게 그린다.
        private const double BudgetMs = 8.0, MaxIntervalMs = 140.0;
        private static double _intervalMs = FrameMs, _frameGlMs;

        // ------------------------------------------------------------------ 공개

        /// <summary>
        /// 몬스터 e 의 지금 모습을 그린 비트맵(PArgb, 한 변 = CellWorld(heightWorld) * ppu 쯤, 칸 한 변은 월드 CellWorld 단위). 아직 못 그리면 null.
        /// 비트맵은 개체가 쥐고 있으므로 바로 화면에 찍고 놓는다.
        /// </summary>
        public static Bitmap Frame(Entity e, ModelSpec spec, float heightWorld, double ppu, long now, bool hurt, int weaponEnhance = 0, int weaponTier = 0, bool allowIdleLod = false, bool allowRemoteIdleReadback = false, Func<uint, int, bool> tryDirect = null)
        {
            if (_shutdown || !Enabled || _stage == Stage.Failed || spec == null || heightWorld <= 0f) return null;
            try
            {
                if (_stage != Stage.Ready) { ModelFor(spec.Path); AdvanceInit(); FrameResourcesPending = _stage != Stage.Failed; return null; }
                if (now != _frameNow) { _frameNow = now; _budget = MaxPerFrame; DrawnLastFrame = _drawn; _drawn = 0; AdaptInterval(); _frameGlMs = 0; _frameReadbackBytes = 0; ReclaimExpiredAsync(now); if (now - _sweepAt > 1000 || now < _sweepAt) { _sweepAt = now; Sweep(now); } }

                GpuModel gm = ModelFor(spec.Path);
                if (gm.State == MState.Parsed && TryUploadSlot()) MeasureUpload(() => Upload(gm));
                if (gm.State != MState.Uploaded) { if (gm.State != MState.Failed) FrameResourcesPending = true; return null; }
                if (!gm.M.Clips.ContainsKey("Idle") && AnimRoles.Find(gm.M, AnimRole.Idle) == null) return null;

                int cell = (int)Math.Ceiling(MonsterCamera.CellWorld(heightWorld) * ppu);
                cell = Math.Max(MinCell, Math.Min(MaxCell, (cell + 15) & ~15));

                Inst it;
                if (!Insts.TryGetValue(e.Id, out it) || it.Model != gm)
                {
                    if (it != null) { ForgetAsync(it); if (it.Bmp != null) Release(it.Bmp); }
                    it = new Inst(); it.Model = gm; it.Anim = new MonsterAnimState(gm.M); Insts[e.Id] = it;
                }
                it.Anim.WalkStride = spec.WalkStride;
                // 0.875s Run clips at normal hero speed (5.5–6.5 units/s).
                it.Anim.RunStride = e.IsPlayer ? 4.8f : Math.Max(0.05f, spec.WalkStride * 2.75f);
                if (e.Dead && !it.Anim.Has(AnimRole.Death)) return null;       // 사망 클립이 없으면 기존 시체 그림(눕힌 그림)으로
                it.Touched = now;

                // 방향: 바라보는 쪽으로 부드럽게 돈다
                if (e.FaceX * e.FaceX + e.FaceY * e.FaceY > 1e-4f && !e.Dead)
                {
                    float tgt = (float)Math.Atan2(e.FaceX, e.FaceY);
                    if (!it.YawSet) { it.Yaw = tgt; it.YawSet = true; }
                    else
                    {
                        float dt = it.LastCall == long.MinValue ? 0f : Math.Min(0.25f, Math.Max(0f, (now - it.LastCall) / 1000f));
                        float d = tgt - it.Yaw;
                        while (d > Math.PI) d -= (float)(2 * Math.PI); while (d < -Math.PI) d += (float)(2 * Math.PI);
                        // Hero turns use a damped shortest-arc response; monsters retain their original rate.
                        if (!e.IsMonster)
                        {
                            dt = Math.Min(dt, 0.05f);
                            float step = Math.Min(10f * dt, Math.Abs(d) * (1f - (float)Math.Exp(-18f * dt)));
                            it.Yaw += Math.Abs(d) <= 0.008f ? d : (d > 0 ? step : -step);
                        }
                        else
                        {
                            dt = Math.Min(dt, 0.05f);
                            float step = Math.Min(TurnRate * dt, Math.Abs(d) * (1f - (float)Math.Exp(-16f * dt)));
                            it.Yaw += Math.Abs(d) <= 0.008f ? d : (d > 0 ? step : -step);
                        }
                        it.Yaw = (float)Math.IEEERemainder(it.Yaw, 2.0 * Math.PI);
                    }
                }
                it.LastCall = now;

                double deathMs = it.Anim.Duration(AnimRole.Death) * 1000.0;
                bool settled = e.Dead && it.Dead && it.DeathStamp == e.DeadAtMs && e.DeadAtMs > 0 && it.Stamp - e.DeadAtMs >= deathMs;     // 쓰러지는 동작이 끝난 시체는 같은 그림
                weaponEnhance = Math.Clamp(weaponEnhance, 0, 20);
                weaponTier = Math.Clamp(weaponTier, 0, 6);
                bool walking = e.AnimationMovingAt(now, out double walked);
                bool running = walking && it.Anim.Has(AnimRole.Run) &&
                    MonsterAnimState.PreferRun(e.IsPlayer, e.IsMonster && MonsterTraits.IsFlying(e.TemplateId), e.Speed, it.Running);
                AnimInput ai = new AnimInput();
                ai.NowMs = now; ai.Dead = e.Dead; ai.DeadAtMs = e.DeadAtMs;
                ai.Walking = walking; ai.Running = running; ai.Walked = walked;
                ai.AttackKind = e.AttackKind; ai.AttackSequence = e.AttackVisualSequence;
                if (e.IsPlayer && (e.TemplateId == 1 || e.TemplateId == 4) && e.AttackKind == 0)
                { ai.ContactClipPhase = gm.ContactPhase; ai.ContactAltClipPhase = gm.AlternateContactPhase; }
                ai.AlternateAttack = e.AlternateBasicAttack && (e.IsMonster || (e.IsPlayer && (e.TemplateId == 1 || e.TemplateId == 4)));
                ai.BasicWindup = e.CastSkillId >= WorldModel.BasicAttackSkillIdBase;
                ai.HeavyHit = !e.IsBoss && e.HitPower >= 0.85f;
                ai.AttackStartMs = e.AttackAnimMs; ai.AttackMs = e.IsMonster ? AttackPose.DurationMs(e) : (int)GameViewer.App.Render.HeroWeapons.TotalMs; ai.HitStartMs = e.HitFlashMs; ai.Seed = (int)(e.Id & 0xFFFF);
                ai.Casting = e.Casting; ai.CastStartMs = e.CastStartMs; ai.CastMs = (int)e.CastTimeMs;
                AnimRole desiredRole = it.Anim.Choose(ref ai);
                bool actionChanged = desiredRole != it.Anim.Role || it.AttackSequence != e.AttackVisualSequence || it.Running != running || it.AttackStamp != e.AttackAnimMs || it.CastStamp != e.CastStartMs || it.HitStamp != e.HitFlashMs || it.Casting != e.Casting || it.Walking != walking;
                // Idle monsters need fewer synchronous readbacks; active actors retain the existing cadence.
                bool idleMonster = desiredRole == AnimRole.Idle && e.IsMonster && !e.IsBoss && !walking && !e.Casting && !e.Dead && !hurt && now - e.AttackAnimMs > AttackPose.DurationMs(e);
                // Optional screen-size LOD: only idle ordinary monsters; never reduce mesh/texture resolution.
                bool idleLod = allowIdleLod && idleMonster && it.Anim.Role == AnimRole.Idle &&
                    now - e.HitFlashMs >= MonsterAnimState.HitMs &&
                    heightWorld * ppu <= (it.IdleLod ? 56.0 : 48.0) &&
                    GameViewer.Core.Config.EngineConfig.Current.Graphics.EnableIdleMonsterAnimationLod;
                double refreshMs = e.IsMonster ? (idleMonster ? Math.Max(66.0, _intervalMs) : _intervalMs) : FrameMs;
                if (idleLod) refreshMs = Math.Max(refreshMs, heightWorld * ppu <= 32.0 ? 150.0 : 100.0);
                // Spread ordinary idle refresh deadlines by stable entity ID.
                if (idleMonster) refreshMs += (double)(e.Id % 7) * 5.0;
                bool lodExit = it.IdleLod && !idleLod;
                bool idleRemoteHero = allowRemoteIdleReadback && e.IsPlayer && !e.IsMonster &&
                    desiredRole == AnimRole.Idle && !walking && !e.Casting && !e.Dead && !hurt &&
                    now - e.AttackAnimMs > ai.AttackMs && now - e.HitFlashMs >= MonsterAnimState.HitMs;
                int pendingMaxAge = idleRemoteHero ? 66 : 250;
                bool pendingCompatible = ((idleMonster && allowIdleLod) || idleRemoteHero) && it.RenderedYaw == it.Yaw &&
                    it.RenderedGain == (e.IsMonster ? 1f : HeroGain) && !lodExit && !actionChanged && it.Dead == e.Dead && it.DeathStamp == e.DeadAtMs && it.Enhance == weaponEnhance && it.WeaponTier == weaponTier && it.Pbr == PbrEnabled && it.Hurt == hurt && it.Bmp != null && it.Bmp.Width == cell;
                if (PollAsync(it, cell, pendingCompatible, now, pendingMaxAge)) return it.Bmp;
                bool asyncCooldown = AsyncCooldownActive(it, now);
                bool fresh = !lodExit && !actionChanged && it.Dead == e.Dead && it.DeathStamp == e.DeadAtMs && it.Enhance == weaponEnhance && it.WeaponTier == weaponTier && it.Pbr == PbrEnabled && it.Bmp != null && it.Bmp.Width == cell && now >= it.Stamp && (settled || now - it.Stamp < refreshMs) && hurt == it.Hurt;
                if (fresh) { ++CacheHits; if (idleLod) ++IdleLodCacheHits; return it.Bmp; }
                // Do not defer a changed material or hit state; ordinary animation may reuse its cache.
                bool visualChanged = lodExit || actionChanged || it.Dead != e.Dead || it.DeathStamp != e.DeadAtMs || it.Hurt != hurt || it.Enhance != weaponEnhance || it.WeaponTier != weaponTier || it.Pbr != PbrEnabled;
                int readbackMiB = GameViewer.Core.Config.EngineConfig.Current.Graphics.MonsterReadbackBudgetMiB;
                if (readbackMiB > 0 && e.IsMonster && !visualChanged && !e.Dead && !e.Casting &&
                    it.Bmp != null && it.Bmp.Width == cell && now >= it.Stamp && now - it.Stamp < 250 &&
                    _frameReadbackBytes + (long)cell * cell * 4 > (long)Math.Clamp(readbackMiB, 1, 64) * 1024 * 1024)
                {
                    ++ReadbackBudgetDeferrals;
                    ++BudgetDeferrals;
                    return it.Bmp;
                }
                // Keep part of the soft budget available for active actors later in draw order.
                if (idleMonster && !visualChanged && (_budget <= 8 || _frameGlMs >= BudgetMs * 0.65) &&
                    it.Bmp != null && it.Bmp.Width == cell && now >= it.Stamp && now - it.Stamp < 250)
                {
                    ++IdleReserveDeferrals;
                    ++BudgetDeferrals;
                    return it.Bmp;
                }
                if (e.IsMonster && !visualChanged && (_frameGlMs > BudgetMs || _budget <= 0) && it.Bmp != null && it.Bmp.Width == cell && now >= it.Stamp && now - it.Stamp < 250)
                { ++BudgetDeferrals; return it.Bmp; }      // 이번 프레임은 이미 많이 그렸다: 지난 그림을 쓴다
                // RQ03B: reuse only a compatible, recent idle pose under PBO pressure.
                if (!asyncCooldown && (idleMonster || idleRemoteHero) &&
                    GameViewer.Core.Logic.RenderWorkPolicy.DeferCompatibleIdle(pendingCompatible,
                        GameViewer.Core.Config.EngineConfig.Current.Graphics.EnableAsyncMonsterReadback, now, it.Stamp, pendingMaxAge) &&
                    DeferIdleReadback(cell))
                {
                    ++BudgetDeferrals;
                    return it.Bmp;
                }
                // Include CPU animation and bitmap allocation in the monster budget.
                long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                it.Anim.Update(ref ai, gm.Palette);
                // Only a synchronous, identical unblended pose can reuse the
                // rendered pixels. Do not change attack/impact/cast priorities.
                if (!visualChanged && it.SynchronousPose && it.Anim.RepeatedExactPose &&
                    it.RenderedYaw == it.Yaw && it.RenderedGain == (e.IsMonster ? 1f : HeroGain) && it.Bmp != null && it.Bmp.Width == cell && now >= it.Stamp)
                {
                    it.Stamp = now; ++CacheHits; ++ExactPoseBitmapHits;
                    return it.Bmp;
                }
                if (e.IsMonster) --_budget;
                ++_drawn;

                if (it.Bmp != null && it.Bmp.Width != cell) { Release(it.Bmp); it.Bmp = null; }
                if (tryDirect == null && it.Bmp == null) it.Bmp = Take(cell);
                bool asyncCandidate = pendingCompatible && now >= it.Stamp && now - it.Stamp < pendingMaxAge;
                if (asyncCandidate && asyncCooldown && GameViewer.Core.Config.EngineConfig.Current.Graphics.EnableAsyncMonsterReadback)
                    ++AsyncCooldownBypasses;
                _asyncOwner = asyncCandidate && !asyncCooldown ? it : null;
                _asyncStamp = now;
                _asyncMaximumAge = pendingMaxAge;
                _asyncSubmitted = false;
                bool direct;
                try { direct = RenderTo(gm, it.Yaw, hurt, e.IsMonster ? 1f : HeroGain, !e.IsMonster, cell, it.Bmp, weaponEnhance, weaponTier, tryDirect, it.Bmp == null ? () => it.Bmp = Take(cell) : null); }
                finally { _asyncOwner = null; }
                if (e.IsMonster)
                {
                    double elapsed = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                    _frameGlMs += elapsed;
                    MonsterRenderMilliseconds += elapsed;
                    ++MonsterRefreshes;
                }
                if ((direct || (!_asyncSubmitted && it.Bmp != null)) && e.IsPlayer && !e.Dead && !e.Casting &&
                    (e.TemplateId == 1 || e.TemplateId == 4) && gm.WeaponProbe != null &&
                    (it.Anim.Role == AnimRole.Attack || it.Anim.Role == AnimRole.AttackAlt || it.Anim.Role == AnimRole.SkillAttack) &&
                    gm.WeaponProbe.Project(gm.M, gm.Palette, _mvp, out it.WeaponA, out it.WeaponB))
                { it.WeaponStamp = now; it.WeaponSequence = e.AttackVisualSequence; }
                else it.WeaponStamp = long.MinValue;
                if (direct)
                {
                    // The display consumed GPU pixels; the old CPU bitmap is NOT fresh.
                    ForgetAsync(it);
                    if (it.Bmp != null) Release(it.Bmp); it.Bmp = null;
                    it.SynchronousPose = false; it.Stamp = 0;
                    ++DirectActorComposites;
                    DirectActorReadbackBytesAvoided += (long)cell * cell * 4;
                    return null;
                }
                it.AttackSequence = e.AttackVisualSequence; it.AttackStamp = e.AttackAnimMs; it.CastStamp = e.CastStartMs; it.HitStamp = e.HitFlashMs; it.Casting = e.Casting; it.Walking = walking; it.Running = running;
                it.RenderedYaw = it.Yaw; it.RenderedGain = e.IsMonster ? 1f : HeroGain; it.SynchronousPose = !_asyncSubmitted;
                it.IdleLod = idleLod; if (!_asyncSubmitted) it.Stamp = now; it.Dead = e.Dead; it.DeathStamp = e.DeadAtMs; it.Hurt = hurt; it.Enhance = weaponEnhance; it.WeaponTier = weaponTier; it.Pbr = PbrEnabled;
                return it.Bmp;
            }
            catch (Exception ex) { Fail("그리기 실패", ex); return null; }
        }

        internal static bool TryWeaponSample(Entity e, long now, out PointF a, out PointF b, out long stamp)
        {
            a = b = default; stamp = 0;
            if (!Insts.TryGetValue(e.Id, out Inst it) || it.WeaponStamp == long.MinValue ||
                it.WeaponStamp > now || now - it.WeaponStamp > 65 || it.WeaponSequence != e.AttackVisualSequence) return false;
            a = it.WeaponA; b = it.WeaponB; stamp = it.WeaponStamp; return true;
        }

        private static void AdaptInterval()
        {
            if (_frameGlMs > BudgetMs) _intervalMs = Math.Min(MaxIntervalMs, _intervalMs + 20.0);
            else if (_frameGlMs > BudgetMs * 0.8) _intervalMs = Math.Min(MaxIntervalMs, _intervalMs + 10.0);
            else if (_frameGlMs < BudgetMs * 0.4) _intervalMs = Math.Max(FrameMs, _intervalMs - 2.0);
        }

        /// <summary>3D 를 쓸 수 있는 상태인지(켜져 있고 GL 초기화가 실패하지 않음). 모델을 읽는 중이어도 true.</summary>
        public static bool Usable { get { return !_shutdown && Enabled && _stage != Stage.Failed; } }

        /// <summary>모델이 3D 로 그릴 수 있게 준비됐는지(파싱 끝, 사망 클립 있음). 준비 전이면 false.</summary>
        public static bool CanDraw(ModelSpec spec)
        {
            if (_shutdown || !Enabled || _stage == Stage.Failed || spec == null) return false;
            GpuModel gm;
            lock (Models) if (!Models.TryGetValue(spec.Path, out gm)) return false;
            return gm.State == MState.Uploaded;
        }

        /// <summary>프로그램 끝에서 부른다.</summary>
        public static void Shutdown()
        {
            _shutdown = true;
            ReleaseAll();
            if (_stage != Stage.Failed) _stage = Stage.Idle;
        }

        // ------------------------------------------------------------------ 모델 읽기/올리기

        private static GpuModel ModelFor(string path)
        {
            GpuModel gm;
            lock (Models)
            {
                if (Models.TryGetValue(path, out gm)) { gm.LastUsed = Environment.TickCount64; return gm; }
                gm = new GpuModel { LastUsed = Environment.TickCount64 }; Models[path] = gm;
            }
            GpuModel g = gm;
            ThreadPool.QueueUserWorkItem(delegate (object o)
            {
                try
                {
                    if (_shutdown) return;
                    GltfModel m = GltfModel.Load(path);
                    if (_shutdown) return;
                    g.M = m; g.Hm = Math.Max(0.2f, m.MaxY); g.Palette = new float[m.PaletteCount * 16];
                    // Optional cosmetic metadata; never fail model loading because of it.
                    try
                    {
                        g.WeaponProbe = WeaponTrailProbe.Find(m, g.Hm);
                        if (g.WeaponProbe != null)
                        {
                            g.ContactPhase = g.WeaponProbe.EstimateContact(m, AnimRoles.Find(m, AnimRole.Attack), g.Hm);
                            g.AlternateContactPhase = g.WeaponProbe.EstimateContact(m, AnimRoles.Find(m, AnimRole.AttackAlt), g.Hm);
                        }
                    }
                    catch (Exception) { g.ContactPhase = g.AlternateContactPhase = 0f; }
                    if (m.PaletteCount > MonsterShaders.MaxBones) throw new InvalidDataException("관절이 너무 많습니다(" + m.PaletteCount + " > " + MonsterShaders.MaxBones + ")");
                    g.PendingVertices = m.BuildVertexBuffer();
                    if (!_shutdown) g.State = MState.Parsed;
                }
                catch (Exception ex) { if (_shutdown) return; Log("모델 읽기 실패 " + path + ": " + ex.Message); g.State = MState.Failed; }
            });
            return gm;
        }

        private static void Upload(GpuModel gm)
        {
            try
            {
                _ctx.EnsureCurrent();                       // 숲 배경 등 다른 컨텍스트가 현재일 수 있다
                GltfModel m = gm.M;
                if (gm.Tex == null)
                {
                float[] vb = gm.PendingVertices;         // 위치3 법선3 uv2 관절4 가중치4
                gm.Vao = Gl.GenVao(); gm.Vbo = Gl.GenBuffer(); gm.Ibo = Gl.GenBuffer();
                Gl.BindVertexArray(gm.Vao);
                Gl.UploadBuffer(Gl.ARRAY_BUFFER, gm.Vbo, vb, vb.Length * 4);
                int st = GltfModel.VertexStride * 4;
                Gl.EnableVertexAttribArray(0); Gl.VertexAttribPointer(0, 3, Gl.FLOAT, 0, st, IntPtr.Zero);
                Gl.EnableVertexAttribArray(1); Gl.VertexAttribPointer(1, 3, Gl.FLOAT, 0, st, (IntPtr)12);
                Gl.EnableVertexAttribArray(2); Gl.VertexAttribPointer(2, 2, Gl.FLOAT, 0, st, (IntPtr)24);
                Gl.EnableVertexAttribArray(3); Gl.VertexAttribPointer(3, 4, Gl.FLOAT, 0, st, (IntPtr)32);
                Gl.EnableVertexAttribArray(4); Gl.VertexAttribPointer(4, 4, Gl.FLOAT, 0, st, (IntPtr)48);
                Gl.UploadBuffer(Gl.ELEMENT_ARRAY_BUFFER, gm.Ibo, m.Indices, m.Indices.Length * 4);
                Gl.BindVertexArray(0);
                gm.GpuBytes = (long)vb.Length * 4 + (long)m.Indices.Length * 4;
                gm.Indices = m.IndexCount;
                gm.Tex = new uint[Math.Max(1, m.Textures.Length)];
                gm.PendingVertices = null;
                return;
                }
                int i = gm.NextTexture;
                gm.Tex[i] = MakeTexture(i < m.Textures.Length ? m.Textures[i] : null, out long textureBytes);
                gm.GpuBytes += textureBytes;
                if (++gm.NextTexture == gm.Tex.Length) gm.State = MState.Uploaded;
            }
            catch (Exception ex) {
                gm.PendingVertices = null; gm.State = MState.Failed;
                try {
                    _ctx.EnsureCurrent();
                    Gl.DeleteVao(gm.Vao); Gl.DeleteBuf(gm.Vbo); Gl.DeleteBuf(gm.Ibo);
                    if (gm.Tex != null) foreach (uint t in gm.Tex) Gl.DeleteTex(t);
                    gm.Vao = gm.Vbo = gm.Ibo = 0; gm.Tex = null; gm.GpuBytes = 0;
                } catch (Exception cleanup) { Log("모델 GPU 정리 실패: " + cleanup); }
                Log("모델 올리기 실패: " + ex);
            }
        }

        private static uint MakeTexture(byte[] bytes) => MakeTexture(bytes, out _);

        private static uint MakeTexture(byte[] bytes, out long estimatedBytes)
        {
            estimatedBytes = 4;
            uint t = Gl.GenTexture();
            try {
            Gl.BindTexture(Gl.TEXTURE_2D, t);
            if (bytes == null)
            {
                byte[] white = { 255, 255, 255, 255 };
                GCHandle hw = GCHandle.Alloc(white, GCHandleType.Pinned);
                try { Gl.TexImage2D(Gl.TEXTURE_2D, 0, (int)Gl.RGBA8, 1, 1, 0, Gl.BGRA, Gl.UNSIGNED_BYTE, hw.AddrOfPinnedObject()); } finally { hw.Free(); }
            }
            else
            {
                using (Bitmap bmp = new Bitmap(new MemoryStream(bytes)))
                {
                    estimatedBytes = (long)bmp.Width * bmp.Height * 4 * 4 / 3;
                    BitmapData bd = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                    try
                    {
                        // 위 줄부터(glTF 의 uv 원점이 왼쪽 위라 뒤집지 않고 그대로 올린다). Stride 가 폭*4 와 다를 수 있어 줄 단위로 모은다.
                        if (bd.Stride == checked(bmp.Width * 4))
                        {
                            Gl.TexImage2D(Gl.TEXTURE_2D, 0, (int)Gl.RGBA8, bmp.Width, bmp.Height, 0, Gl.BGRA, Gl.UNSIGNED_BYTE, bd.Scan0);
                        }
                        else
                        {
                            byte[] buf = new byte[checked(bmp.Width * bmp.Height * 4)];
                        for (int y = 0; y < bmp.Height; ++y) Marshal.Copy(IntPtr.Add(bd.Scan0, y * bd.Stride), buf, y * bmp.Width * 4, bmp.Width * 4);
                        GCHandle h = GCHandle.Alloc(buf, GCHandleType.Pinned);
                        try { Gl.TexImage2D(Gl.TEXTURE_2D, 0, (int)Gl.RGBA8, bmp.Width, bmp.Height, 0, Gl.BGRA, Gl.UNSIGNED_BYTE, h.AddrOfPinnedObject()); } finally { h.Free(); }
                        }
                    }
                    finally { bmp.UnlockBits(bd); }
                }
            }
            Gl.TexParameteri(Gl.TEXTURE_2D, Gl.TEXTURE_MIN_FILTER, Gl.LINEAR_MIPMAP_LINEAR); Gl.TexParameteri(Gl.TEXTURE_2D, Gl.TEXTURE_MAG_FILTER, Gl.LINEAR);
            Gl.TexParameteri(Gl.TEXTURE_2D, Gl.TEXTURE_WRAP_S, Gl.CLAMP_TO_EDGE); Gl.TexParameteri(Gl.TEXTURE_2D, Gl.TEXTURE_WRAP_T, Gl.CLAMP_TO_EDGE);
            Gl.GenerateMipmap(Gl.TEXTURE_2D);
            return t;
            } catch { Gl.DeleteTex(t); throw; }
        }

        // ------------------------------------------------------------------ 초기화/그리기

        private static System.Collections.Generic.IEnumerator<int> _initSteps;
        private static void AdvanceInit()
        {
            if (_shutdown || _stage == Stage.Ready || _stage == Stage.Failed || !TryUploadSlot()) return;
            if (_initSteps == null)
            {
                _stage = Stage.Initializing;
                _initSteps = InitSteps().GetEnumerator();
            }
            if (_ctx != null) _ctx.EnsureCurrent();
            if (!_initSteps.MoveNext()) { _initSteps.Dispose(); _initSteps = null; _stage = Stage.Ready; }
        }

        private static System.Collections.Generic.IEnumerable<int> InitSteps()
        {
            _ctx = new GlContext();
            var share = ZoneGl.ShareSource;
            SharedRenderContext.Create(_ctx, share, Log);
            _ctx.EnsureCurrent();
            _textureDomain = GameViewer.App.Render.GpuTextureDomain.CaptureCurrent();
            yield return 0;
            _prog = Build(MonsterShaders.Vs, MonsterShaders.Fs);
            _enhance = Gl.GetUniformLocation(_prog, "uEnhance");
            _weaponTier = Gl.GetUniformLocation(_prog, "uWeaponTier");
            _pbr = Gl.GetUniformLocation(_prog, "uPbr"); _base = Gl.GetUniformLocation(_prog, "uBase");
            _hasBase = Gl.GetUniformLocation(_prog, "uHasBase"); _metal = Gl.GetUniformLocation(_prog, "uMetal");
            _rough = Gl.GetUniformLocation(_prog, "uRough"); _emissive = Gl.GetUniformLocation(_prog, "uEmissive");
            _cutoff = Gl.GetUniformLocation(_prog, "uCutoff");
            _normalMap = Gl.GetUniformLocation(_prog, "uNormalMap"); _hasNormal = Gl.GetUniformLocation(_prog, "uHasNormal");
            _mrMap = Gl.GetUniformLocation(_prog, "uMrMap"); _hasMr = Gl.GetUniformLocation(_prog, "uHasMr");
            _aoMap = Gl.GetUniformLocation(_prog, "uAoMap"); _hasAo = Gl.GetUniformLocation(_prog, "uHasAo");
            _emissiveMap = Gl.GetUniformLocation(_prog, "uEmissiveMap"); _hasEmissive = Gl.GetUniformLocation(_prog, "uHasEmissive");
            _normalScale = Gl.GetUniformLocation(_prog, "uNormalScale"); _aoStrength = Gl.GetUniformLocation(_prog, "uAoStrength");
            _uBones = Gl.GetUniformLocation(_prog, "uBones[0]"); _uMvp = Gl.GetUniformLocation(_prog, "uMvp"); _uRot = Gl.GetUniformLocation(_prog, "uRot");
            _uTex = Gl.GetUniformLocation(_prog, "uTex"); _uFlash = Gl.GetUniformLocation(_prog, "uFlash"); _uGain = Gl.GetUniformLocation(_prog, "uGain"); _uHero = Gl.GetUniformLocation(_prog, "uHero");

            yield return 0;
            _resTex = Gl.GenTexture(); Gl.BindTexture(Gl.TEXTURE_2D, _resTex);
            Gl.TexImage2D(Gl.TEXTURE_2D, 0, (int)Gl.RGBA8, MaxCell, MaxCell, 0, Gl.RGBA, Gl.UNSIGNED_BYTE, IntPtr.Zero);
            Gl.TexParameteri(Gl.TEXTURE_2D, Gl.TEXTURE_MIN_FILTER, Gl.NEAREST); Gl.TexParameteri(Gl.TEXTURE_2D, Gl.TEXTURE_MAG_FILTER, Gl.NEAREST);
            _resFbo = Gl.GenFbo(); Gl.BindFramebuffer(Gl.FRAMEBUFFER, _resFbo);
            Gl.FramebufferTexture2D(Gl.FRAMEBUFFER, Gl.COLOR_ATTACHMENT0, Gl.TEXTURE_2D, _resTex, 0);

            yield return 0;
            int maxS; Gl.GetIntegerv(Gl.MAX_SAMPLES, out maxS);
            int want = maxS >= 4 ? 4 : Math.Min(2, maxS);
            _samples = 0;
            for (; want >= 2 && _samples == 0; want = want == 4 ? 2 : 0)
            {
                _msColor = Gl.GenRbo(); Gl.BindRenderbuffer(Gl.RENDERBUFFER, _msColor); Gl.RenderbufferStorageMultisample(Gl.RENDERBUFFER, want, Gl.RGBA8, MaxCell, MaxCell);
                _msDepth = Gl.GenRbo(); Gl.BindRenderbuffer(Gl.RENDERBUFFER, _msDepth); Gl.RenderbufferStorageMultisample(Gl.RENDERBUFFER, want, Gl.DEPTH_COMPONENT24, MaxCell, MaxCell);
                _msFbo = Gl.GenFbo(); Gl.BindFramebuffer(Gl.FRAMEBUFFER, _msFbo);
                Gl.FramebufferRenderbuffer(Gl.FRAMEBUFFER, Gl.COLOR_ATTACHMENT0, Gl.RENDERBUFFER, _msColor);
                Gl.FramebufferRenderbuffer(Gl.FRAMEBUFFER, Gl.DEPTH_ATTACHMENT, Gl.RENDERBUFFER, _msDepth);
                if (Gl.CheckFramebufferStatus(Gl.FRAMEBUFFER) == Gl.FRAMEBUFFER_COMPLETE) _samples = want;
                else { Gl.DeleteFbo(_msFbo); Gl.DeleteRbo(_msColor); Gl.DeleteRbo(_msDepth); _msFbo = _msColor = _msDepth = 0; }
            }
            if (_samples == 0)
            {
                // 다중표본을 못 쓰면 해상 FBO 에 바로 그린다(깊이 버퍼를 붙인다)
                _resDepth = Gl.GenRbo(); Gl.BindRenderbuffer(Gl.RENDERBUFFER, _resDepth);
                Gl.RenderbufferStorageMultisample(Gl.RENDERBUFFER, 0, Gl.DEPTH_COMPONENT24, MaxCell, MaxCell);
                Gl.BindFramebuffer(Gl.FRAMEBUFFER, _resFbo);
                Gl.FramebufferRenderbuffer(Gl.FRAMEBUFFER, Gl.DEPTH_ATTACHMENT, Gl.RENDERBUFFER, _resDepth);
            }
            Gl.BindFramebuffer(Gl.FRAMEBUFFER, _resFbo);
            if (Gl.CheckFramebufferStatus(Gl.FRAMEBUFFER) != Gl.FRAMEBUFFER_COMPLETE) throw new InvalidOperationException("몬스터 해상 FBO 가 완성되지 않았습니다.");
            Gl.BindFramebuffer(Gl.FRAMEBUFFER, 0);
            Status = _ctx.Description + " (" + (_samples > 1 ? _samples + "x MSAA" : "MSAA 없음") + ")";
            Console.WriteLine("몬스터 3D 사용: " + Status);
        }

        // All maps share the existing per-image GPU texture storage. No extra texture ownership.
        private static bool HasMap(GpuModel gm, int index)
        {
            return index >= 0 && index < gm.M.Textures.Length && index < gm.Tex.Length
                && gm.M.Textures[index] != null && gm.Tex[index] != 0;
        }

        private static void BindMap(GpuModel gm, int index, uint unit, int sampler, int present, ref uint bound, ref int knownUnits)
        {
            bool valid = HasMap(gm, index);
            uint texture = valid ? gm.Tex[index] : 0u;
            int unitBit = 1 << (int)unit;
            if ((knownUnits & unitBit) == 0 || bound != texture)
            {
                Gl.ActiveTexture(Gl.TEXTURE0 + unit);
                Gl.BindTexture(Gl.TEXTURE_2D, texture);
                bound = texture;
                knownUnits |= unitBit;
            }
            else ++ActorAuxTextureBindsAvoided;
            Gl.Uniform1i(sampler, (int)unit);
            Gl.Uniform1i(present, valid ? 1 : 0);
        }

        // Both model painters own this private 1024-square FBO. Only the drawn
        // cell is ever resolved, copied, read back, or sampled by the actor shader.
        // Limit clears to small cells; large cells retain the full fast-clear path.
        public static long ActorCellClears { get; private set; }
        public static long ActorFullClears { get; private set; }
        public static long ActorClearPixelsExcluded { get; private set; }
        public static long ActorAuxTextureBindsAvoided { get; private set; }
        private static void ClearActorCell(int cell)
        {
            const uint mask = Gl.COLOR_BUFFER_BIT | Gl.DEPTH_BUFFER_BIT;
            if (cell > 0 && cell <= MaxCell / 2)
            {
                Gl.Scissor(0, 0, cell, cell);
                Gl.Enable(Gl.SCISSOR_TEST);
                try { Gl.Clear(mask); }
                finally { Gl.Disable(Gl.SCISSOR_TEST); }
                ++ActorCellClears;
                ActorClearPixelsExcluded += (long)MaxCell * MaxCell - (long)cell * cell;
            }
            else
            {
                Gl.Disable(Gl.SCISSOR_TEST);
                Gl.Clear(mask);
                ++ActorFullClears;
            }
        }

        public static long DirectActorComposites { get; private set; }
        public static long DirectActorResolveRequests { get; private set; }
        public static long DirectActorResolveRejected { get; private set; }
        public static long DirectActorReadbackBytesAvoided { get; private set; }
        internal const int ResolveTextureSide = MaxCell;

        private static bool RenderTo(GpuModel gm, float yaw, bool hurt, float gain, bool hero, int cell, Bitmap dst, int weaponEnhance, int weaponTier, Func<uint, int, bool> tryDirect, Func<Bitmap> fallbackBitmap)
        {
            _ctx.EnsureCurrent();
            uint drawFbo = _samples > 1 ? _msFbo : _resFbo;
            Gl.BindFramebuffer(Gl.FRAMEBUFFER, drawFbo);
            Gl.Viewport(0, 0, cell, cell);
            Gl.ClearColor(0f, 0f, 0f, 0f);
            Gl.DepthMask(1);
            Gl.Enable(Gl.DEPTH_TEST); Gl.DepthFunc(Gl.LESS);
            Gl.Enable(Gl.CULL_FACE); Gl.CullFace(Gl.BACK); Gl.FrontFace(Gl.CCW);
            Gl.Disable(Gl.BLEND);
            ClearActorCell(cell);

            MonsterCamera.Build(yaw, gm.Hm, _mvp, _rot);
            Gl.UseProgram(_prog);
            Gl.UniformMatrix4fv(_uBones, gm.M.PaletteCount, 0, gm.Palette);
            Gl.Mat(_uMvp, _mvp); Gl.Mat(_uRot, _rot);
            Gl.Uniform1f(_uFlash, hurt ? 1f : 0f); Gl.Uniform1f(_uGain, gain); Gl.Uniform1f(_uHero, hero ? 1f : 0f);
            Gl.ActiveTexture(Gl.TEXTURE0); Gl.Uniform1i(_uTex, 0);
            Gl.BindVertexArray(gm.Vao);
            GltfModel.Part[] parts = gm.M.Parts;
            uint? boundBaseTexture = null;
            bool cullEnabled = true;
            int previousMaterial = int.MinValue;
            // Only trust bindings established in this actor draw. No cross-context
            // state cache; first use always binds, even if the map is missing.
            Span<uint> boundAux = stackalloc uint[4];
            int knownAuxUnits = 0;
            bool usedPbrMaps = false;
            for (int i = 0; i < parts.Length; ++i)             // 프리미티브마다 텍스처가 다를 수 있다(몸/무기)
            {
                var mat = parts[i].Material >= 0 && parts[i].Material < gm.M.Materials.Length ? gm.M.Materials[parts[i].Material] : null;
                bool usePbr = PbrEnabled && mat != null && mat.AlphaMode != "BLEND";
                // Material uniforms and auxiliary texture units remain valid across adjacent draws.
                // Reset the cache for each actor; never reorder primitives or share state across contexts.
                int materialKey = usePbr ? parts[i].Material : -1;
                if (materialKey != previousMaterial)
                {
                    Gl.Uniform1i(_pbr, usePbr ? 1 : 0);
                    // Only explicitly named weapon materials; never tint skin or whole-body atlases.
                    string name = mat?.Name;
                    bool weapon = name != null && (name.Equals("weapon", StringComparison.OrdinalIgnoreCase) || name.StartsWith("weapon_", StringComparison.OrdinalIgnoreCase) || name.Equals("Warrior_Sword_Texture", StringComparison.OrdinalIgnoreCase));
                    Gl.Uniform1f(_enhance, usePbr && hero && weapon ? weaponEnhance / 20f : 0f);
                    Gl.Uniform1f(_weaponTier, usePbr && hero && weapon ? weaponTier : 0f);
                    if (usePbr)
                    {
                        usedPbrMaps = true;
                        Gl.Uniform4f(_base, mat.BaseColor[0], mat.BaseColor[1], mat.BaseColor[2], mat.BaseColor[3]);
                        Gl.Uniform1i(_hasBase, HasMap(gm, mat.BaseTexture) ? 1 : 0);
                        BindMap(gm, mat.NormalTexture, 1, _normalMap, _hasNormal, ref boundAux[0], ref knownAuxUnits);
                        BindMap(gm, mat.MetallicRoughnessTexture, 2, _mrMap, _hasMr, ref boundAux[1], ref knownAuxUnits);
                        BindMap(gm, mat.OcclusionTexture, 3, _aoMap, _hasAo, ref boundAux[2], ref knownAuxUnits);
                        BindMap(gm, mat.EmissiveTexture, 4, _emissiveMap, _hasEmissive, ref boundAux[3], ref knownAuxUnits);
                        Gl.Uniform1f(_normalScale, mat.NormalScale);
                        Gl.Uniform1f(_aoStrength, mat.OcclusionStrength);
                        Gl.ActiveTexture(Gl.TEXTURE0);
                        Gl.Uniform1f(_metal, mat.Metallic); Gl.Uniform1f(_rough, mat.Roughness);
                        Gl.Uniform3f(_emissive, mat.Emissive[0], mat.Emissive[1], mat.Emissive[2]);
                        Gl.Uniform1f(_cutoff, mat.AlphaMode == "MASK" ? mat.AlphaCutoff : -1f);
                    }
                    previousMaterial = materialKey;
                }
                bool wantCull = !usePbr || !mat.DoubleSided;
                if (wantCull != cullEnabled)
                {
                    if (wantCull) Gl.Enable(Gl.CULL_FACE); else Gl.Disable(Gl.CULL_FACE);
                    cullEnabled = wantCull;
                }
                uint baseTexture = gm.Tex[Math.Clamp(parts[i].Texture, 0, gm.Tex.Length - 1)];
                if (boundBaseTexture != baseTexture)
                {
                    Gl.BindTexture(Gl.TEXTURE_2D, baseTexture);
                    boundBaseTexture = baseTexture;
                }
                Gl.DrawElements(Gl.TRIANGLES, parts[i].IndexCount, Gl.UNSIGNED_INT, (IntPtr)(parts[i].IndexStart * 4));
            }
            if (!cullEnabled) Gl.Enable(Gl.CULL_FACE);
            if (usedPbrMaps)
            {
                for (uint unit = 1; unit <= 4; unit++)
                {
                    Gl.ActiveTexture(Gl.TEXTURE0 + unit);
                    Gl.BindTexture(Gl.TEXTURE_2D, 0);
                }
                Gl.ActiveTexture(Gl.TEXTURE0);
            }
            Gl.BindVertexArray(0);
            return Resolve(cell, dst, tryDirect, fallbackBitmap);
        }

        /// <summary>그려 둔 FBO 를 해상(다중표본이면)하고 읽어 비트맵으로 옮긴다. 몬스터/영웅과 펫이 같이 쓴다.</summary>
        private static bool Resolve(int cell, Bitmap dst, Func<uint, int, bool> tryDirect = null, Func<Bitmap> fallbackBitmap = null)
        {
            long resolveStart = System.Diagnostics.Stopwatch.GetTimestamp();
            if (_samples > 1)
            {
                Gl.BindFramebuffer(Gl.READ_FRAMEBUFFER, _msFbo); Gl.BindFramebuffer(Gl.DRAW_FRAMEBUFFER, _resFbo);
                Gl.BlitFramebuffer(0, 0, cell, cell, 0, 0, cell, cell, Gl.COLOR_BUFFER_BIT, (uint)Gl.NEAREST);
            }
            if (tryDirect != null) ++DirectActorResolveRequests;
            if (DirectActorPresentationAvailable && tryDirect != null && SharesZone(ZoneGl.ShareSource) &&
                TryDirectSnapshot(cell, tryDirect)) return true;
            if (tryDirect != null) ++DirectActorResolveRejected;
            dst ??= fallbackBitmap?.Invoke() ?? throw new InvalidOperationException("Actor fallback bitmap unavailable");
            Gl.BindFramebuffer(Gl.READ_FRAMEBUFFER, _resFbo);
            Gl.ReadBuffer(Gl.COLOR_ATTACHMENT0);
            Gl.PixelStorei(Gl.PACK_ALIGNMENT, 1);
            long readStart = System.Diagnostics.Stopwatch.GetTimestamp();
            ResolveMilliseconds += (readStart - resolveStart) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            if (_asyncOwner != null && SubmitAsync(_asyncOwner, cell, _asyncStamp, _asyncMaximumAge))
            {
                AsyncSubmitMilliseconds += (System.Diagnostics.Stopwatch.GetTimestamp() - readStart) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                _asyncSubmitted = true;
                ReadbackBytes += (long)cell * cell * 4;
                _frameReadbackBytes += (long)cell * cell * 4;
                ++ReadbackCalls;
                Gl.BindFramebuffer(Gl.FRAMEBUFFER, 0);
                return false;
            }
            Gl.ReadPixels(0, 0, cell, cell, Gl.BGRA, Gl.UNSIGNED_BYTE, Marshal.UnsafeAddrOfPinnedArrayElement(_px, 0));
            ReadbackMilliseconds += (System.Diagnostics.Stopwatch.GetTimestamp() - readStart) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            long bytes = (long)cell * cell * 4;
            ReadbackBytes += bytes;
            _frameReadbackBytes += bytes;
            ++ReadbackCalls;
            Gl.BindFramebuffer(Gl.FRAMEBUFFER, 0);
            if (!_errLogged) { uint err = Gl.GetError(); if (err != 0) { _errLogged = true; Log("GL 오류 0x" + err.ToString("X") + " (몬스터 그리기)"); } }

            long copyStart = System.Diagnostics.Stopwatch.GetTimestamp();
            CopyReadbackRows(Marshal.UnsafeAddrOfPinnedArrayElement(_px, 0), dst, cell);
            ReadbackCopyMilliseconds += (System.Diagnostics.Stopwatch.GetTimestamp() - copyStart) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            return false;
        }

        private static bool TryDirectSnapshot(int cell, Func<uint, int, bool> consume)
        {
            bool accepted = false;
            try
            {
                // No CPU readback, no change to MSAA or the readback PBO.
                // Copy only the resolved cell into equally sized texture storage.
                if (Gl.GetError() != 0) return false;
                Gl.GetIntegerv(0x8069u, out int oldTexture);
                Gl.GetIntegerv(0x88EFu, out int oldUnpack);
                try
                {
                    if (_directSnapshot == 0)
                    {
                        Gl.BindBuffer(0x88ECu, 0);
                        _directSnapshot = Gl.GenTexture();
                        if (_directSnapshot == 0) throw new InvalidOperationException("Actor snapshot name unavailable");
                        Gl.BindTexture(Gl.TEXTURE_2D, _directSnapshot);
                        Gl.TexImage2D(Gl.TEXTURE_2D, 0, (int)Gl.RGBA8, MaxCell, MaxCell, 0, Gl.RGBA, Gl.UNSIGNED_BYTE, IntPtr.Zero);
                        Gl.TexParameteri(Gl.TEXTURE_2D, Gl.TEXTURE_MIN_FILTER, Gl.NEAREST);
                        Gl.TexParameteri(Gl.TEXTURE_2D, Gl.TEXTURE_MAG_FILTER, Gl.NEAREST);
                        Gl.TexParameteri(Gl.TEXTURE_2D, Gl.TEXTURE_WRAP_S, Gl.CLAMP_TO_EDGE);
                        Gl.TexParameteri(Gl.TEXTURE_2D, Gl.TEXTURE_WRAP_T, Gl.CLAMP_TO_EDGE);
                    }
                    Gl.BindFramebuffer(Gl.READ_FRAMEBUFFER, _resFbo);
                    Gl.ReadBuffer(Gl.COLOR_ATTACHMENT0);
                    Gl.BindTexture(Gl.TEXTURE_2D, _directSnapshot);
                    Gl.CopyTexSubImage2D(Gl.TEXTURE_2D, 0, 0, 0, 0, 0, cell, cell);
                    if (Gl.GetError() != 0) throw new InvalidOperationException("Actor snapshot copy rejected");
                    ++DirectSnapshotCopies;
                }
                finally
                {
                    Gl.BindTexture(Gl.TEXTURE_2D, unchecked((uint)oldTexture));
                    Gl.BindBuffer(0x88ECu, unchecked((uint)oldUnpack));
                    Gl.BindFramebuffer(Gl.FRAMEBUFFER, 0);
                }
                var transfer = SharedActorFence.TryBegin(_ctx);
                if (transfer == null) return false;
                try { accepted = consume(_directSnapshot, cell); }
                finally { transfer.EndProducer(() => _ctx.EnsureCurrent()); }
            }
            catch (Exception ex)
            {
                // Do not reuse or delete potentially in-flight snapshot storage
                // during gameplay. The original resolve texture remains private.
                _directActorQuarantined = true;
                ++DirectSnapshotFaults;
                Log("RP82 actor direct quarantined: " + ex.Message);
                // Failure to restore the actual producer is a real GL failure,
                // not an optional composition failure; let existing recovery handle it.
                _ctx.EnsureCurrent();
            }
            // A committed prefix must not be replayed even if reverse fencing failed.
            return accepted;
        }

        // ------------------------------------------------------------------ 보조

        private static Bitmap Take(int cell)
        {
            if (Spare.TryGetValue(cell, out var pool) && pool.Count != 0)
            {
                Bitmap bitmap = pool.Pop();
                _spareBytes -= (long)cell * cell * 4;
                ++BitmapPoolHits;
                return bitmap;
            }
            ++BitmapPoolMisses;
            return new Bitmap(cell, cell, PixelFormat.Format32bppPArgb);
        }

        private static void Release(Bitmap b)
        {
            int cell = b.Width;
            long bytes = (long)cell * cell * 4;
            if (_spareBytes + bytes > SpareLimitBytes)
            {
                ++BitmapPoolDrops; b.Dispose(); return;
            }
            if (!Spare.TryGetValue(cell, out var pool))
                Spare[cell] = pool = new Stack<Bitmap>(SparePerSize);
            if (pool.Count >= SparePerSize)
            {
                ++BitmapPoolDrops; b.Dispose(); return;
            }
            pool.Push(b); _spareBytes += bytes;
        }

        private static void Sweep(long now)
        {
            SweepIds.Clear();
            foreach (KeyValuePair<ulong, Inst> kv in Insts)
                if (now - kv.Value.Touched > KeepMs || now < kv.Value.Touched) SweepIds.Add(kv.Key);
            foreach (ulong id in SweepIds) { Inst it = Insts[id]; if (it.Bmp != null) Release(it.Bmp); ForgetAsync(Insts[id]); Insts.Remove(id); }
            SweepIds.Clear();
            TrimModelCache();
        }

        // Soft budget for model buffers and RGBA mipmaps only, not total VRAM.
        private static void TrimModelCache()
        {
            var cfg = GameViewer.Core.Config.EngineConfig.Current.Graphics;
            long budget = Math.Clamp(cfg.ModelGpuCacheMiB, 64, 2048) * 1048576L;
            lock (Models)
            {
                long bytes = 0;
                foreach (var model in Models.Values) bytes += model.GpuBytes;
                ObservedModelGpuBytes = bytes;
                if (bytes <= budget || _ctx == null) return;
                long started = System.Diagnostics.Stopwatch.GetTimestamp();
                try
                {
                    foreach (var instance in Insts.Values) ActiveModels.Add(instance.Model);
                    long tick = Environment.TickCount64;
                    long keepMs = Math.Clamp(cfg.ModelGpuKeepSeconds, 5, 600) * 1000L;
                    foreach (var pair in Models)
                        if (pair.Value.State == MState.Uploaded && !ActiveModels.Contains(pair.Value) &&
                            tick - pair.Value.LastUsed >= keepMs)
                            TrimCandidates.Add(pair);
                    if (TrimCandidates.Count == 0) return;
                    TrimCandidates.Sort((x, y) => x.Value.LastUsed.CompareTo(y.Value.LastUsed));
                    _ctx.EnsureCurrent();
                    int evicted = 0;
                    foreach (var pair in TrimCandidates)
                    {
                        if (bytes <= budget || evicted >= MaxModelEvictionsPerSweep) break;
                        var gm = pair.Value;
                        Gl.DeleteVao(gm.Vao); Gl.DeleteBuf(gm.Vbo); Gl.DeleteBuf(gm.Ibo);
                        if (gm.Tex != null) foreach (uint texture in gm.Tex) Gl.DeleteTex(texture);
                        bytes -= gm.GpuBytes;
                        Models.Remove(pair.Key);
                        ++evicted;
                        ++ModelCacheEvictions;
                    }
                    ObservedModelGpuBytes = bytes;
                }
                finally
                {
                    ActiveModels.Clear();
                    TrimCandidates.Clear();
                    ModelTrimMilliseconds += (System.Diagnostics.Stopwatch.GetTimestamp() - started)
                        * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                }
            }
        }

        private static uint Build(string vs, string fs)
        {
            uint v = Compile(Gl.VERTEX_SHADER, vs, "monster.vs"), f = Compile(Gl.FRAGMENT_SHADER, fs, "monster.fs");
            uint p = Gl.CreateProgram(); Gl.AttachShader(p, v); Gl.AttachShader(p, f); Gl.LinkProgram(p);
            int ok; Gl.GetProgramiv(p, Gl.LINK_STATUS, out ok);
            if (ok == 0)
            {
                int len; StringBuilder log = new StringBuilder(4096); Gl.GetProgramInfoLog(p, log.Capacity, out len, log);
                throw new InvalidOperationException("monster 프로그램 링크 실패: " + log);
            }
            Gl.DeleteShader(v); Gl.DeleteShader(f);
            return p;
        }

        private static uint Compile(uint type, string src, string name)
        {
            uint s = Gl.CreateShader(type);
            Gl.ShaderSource(s, 1, new[] { src }, null);
            Gl.CompileShader(s);
            int ok; Gl.GetShaderiv(s, Gl.COMPILE_STATUS, out ok);
            if (ok == 0)
            {
                int len; StringBuilder log = new StringBuilder(4096); Gl.GetShaderInfoLog(s, log.Capacity, out len, log);
                throw new InvalidOperationException(name + " 컴파일 실패: " + log);
            }
            return s;
        }

        private static void Fail(string what, Exception e)
        {
            _stage = Stage.Failed;
            Status = "사용 안 함: " + what + " - " + e.Message;
            Log(what + ": " + e);
            GameViewer.App.GameCanvas.WritePerformanceLog("RP80HF ACTOR-3D-FAIL " +
                what + ": " + e.ToString().Replace("\r", " ").Replace("\n", " "));
            ReleaseAll();
        }

        private static void ReleaseAll()
        {
            _textureDomain?.Invalidate();
            _textureDomain = null;
            if (_initSteps != null) { _initSteps.Dispose(); _initSteps = null; }
            _lastUploadTick = 0;
            foreach (Inst it in Insts.Values) if (it.Bmp != null) it.Bmp.Dispose();
            Insts.Clear();
            foreach (var pool in Spare.Values)
                foreach (Bitmap b in pool) b.Dispose();
            Spare.Clear(); _spareBytes = 0; SweepIds.Clear();
            if (Pet.Bmp != null) { Pet.Bmp.Dispose(); Pet.Bmp = null; }
            try
            {
                if (_ctx != null)
                {
                    _ctx.EnsureCurrent();
                    ReleaseAsync();
                    ReleasePet();
                    lock (Models)
                        foreach (GpuModel gm in Models.Values) { Gl.DeleteVao(gm.Vao); Gl.DeleteBuf(gm.Vbo); Gl.DeleteBuf(gm.Ibo); if (gm.Tex != null) foreach (uint t in gm.Tex) Gl.DeleteTex(t); }
                    Gl.DeleteFbo(_msFbo); Gl.DeleteFbo(_resFbo); Gl.DeleteRbo(_msColor); Gl.DeleteRbo(_msDepth); Gl.DeleteRbo(_resDepth); Gl.DeleteTex(_resTex);
                    if (!_directActorQuarantined) Gl.DeleteTex(_directSnapshot); // otherwise retire with share group
                    if (_prog != 0) Gl.DeleteProgram(_prog);
                }
            }
            catch (Exception) { /* 종료 중 오류는 무시 */ }
            lock (Models) Models.Clear();
            ActiveModels.Clear(); TrimCandidates.Clear(); ObservedModelGpuBytes = 0;
            _directSnapshot = 0; _directActorQuarantined = false;
            _msFbo = _resFbo = _msColor = _msDepth = _resDepth = _resTex = _prog = 0;
            if (_ctx != null) { try { _ctx.Dispose(); } catch (Exception) { } _ctx = null; }
            ResetAsyncStateAfterContextLoss();
        }

        private static void Log(string text)
        {
            try { File.AppendAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ForestGL.log"), DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + text + "\r\n"); }
            catch (Exception) { /* 로그를 못 남겨도 기존 그림으로 계속된다 */ }
        }
    }
}
