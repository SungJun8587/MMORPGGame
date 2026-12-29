// MonsterSystem.cs : 필드 존에 몬스터를 스폰하고 AI(대기/추적/공격/복귀)와 어그로를 구동하는 시스템.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Diagnostics;
using System.Text;
using Core.Util;
using Game.Generated;

namespace Game.ZoneCore;

/// <summary>
/// 몬스터 AI 튜닝값.
/// <list type="bullet">
/// <item>ThinkIntervalMs : 몬스터 한 마리의 사고 주기(ms). 작을수록 반응이 빠르고 비용이 는다</item>
/// <item>RepathDistance : 추적 중 대상이 이만큼 움직여야 이동 명령을 다시 내린다(이동 브로드캐스트 억제)</item>
/// <item>EngageRatio : 사거리의 이 비율 안에 들어오면 이동을 멈추고 공격한다 (0 초과 1 이하)</item>
/// <item>PathMaxNodes : 우회 경로탐색 한 번에 펼칠 수 있는 셀 수 상한(1 이상)</item>
/// <item>PathSearchesPerTick : 한 틱에 할 수 있는 경로탐색 횟수(1 이상). 0이면 막힌 몬스터가 포기도 이동도 못 하므로 Validate()가 거부한다</item>
/// <item>PathRetryMs : 경로를 못 찾은 몬스터가 다시 탐색하기까지, 닿을 수 없는 대상을 포기한 뒤 다시 선공하기까지 기다리는 시간(ms)</item>
/// <item>MaxMonsters : 이 존에 스폰할 수 있는 몬스터 총 마릿수 상한. 스폰 테이블 합계가 넘으면 Validate()가 거부한다</item>
/// <item>HealThreatRange : 치유 위협을 받는 몬스터를 찾는 반경(치유받은 대상 기준). 0이면 치유 위협이 없다</item>
/// <item>HealThreatPercent : 실제 회복량 중 위협으로 쌓이는 비율(%). 치유자는 치유받은 대상이 어그로 표에 있는 몬스터마다 이만큼 위협을 얻는다</item>
/// </list>
/// </summary>
public sealed class MonsterSystemConfig
{
    public uint ThinkIntervalMs = 100;
    public float RepathDistance = 1.5f;
    public float EngageRatio = 0.9f;
    public uint PathMaxNodes = BlockMap.DefaultPathNodes;
    public uint PathSearchesPerTick = 4;
    public uint PathRetryMs = 2000;
    public uint MaxMonsters = (uint)MonsterData.MaxSpawnPerZone;
    public float HealThreatRange = 20.0f;
    public uint HealThreatPercent = 50;
    public bool BasicAttackWindup = true;      // true 면 기본 공격이 예비 동작(윈드업) 뒤에 들어간다. 그 사이 대상이 사거리 밖으로 피하면 빗나간다

    public MonsterSystemConfig Clone() => (MonsterSystemConfig)MemberwiseClone();
}

/// <summary>
/// 필드 존에 몬스터를 스폰하고 AI(대기/추적/공격/복귀)와 어그로를 구동하는 시스템.
/// 존(FieldZoneBase)을 상속하지 않고 참조로 사용하는 구성 요소이므로, 어떤 존 클래스에도 붙일 수 있다.
/// 존 클래스가 연결해야 하는 지점:
///   - 구동 전    : Validate() 후 SpawnAll()
///   - 매 틱      : OnUpdate()에서 이동 갱신 뒤 Update() (이동 갱신 중 호출 금지)
///   - 훅 전달    : OnEntityDamaged -> OnDamaged, OnEntityDied -> OnDied, OnEntityRespawned -> OnRespawned, OnEntityRemoved -> OnRemoved
///   - 정책 전달  : GetRespawnDelayMs/GetRespawnPos를 같은 이름의 존 가상 함수에서 위임
/// 모든 메서드는 존 스레드에서만 호출한다.
/// 비용 모델: 시야에 플레이어가 있는 몬스터만 활성 목록에 오르고, 활성 몬스터도 ThinkIntervalMs마다 한 번만 사고한다.
/// </summary>
public sealed class MonsterSystem
{
    private const float ArriveDistanceSq = 0.25f;       // 복귀 도착으로 보는 거리(0.5 units)의 제곱
    /// <summary>기본 공격 예비 동작용 가상 스킬 ID 대역(데이터 표에는 없다). 클라이언트는 이 대역이면 "몬스터가 공격을 준비한다"로 그린다.</summary>
    public const uint BasicAttackSkillIdBase = 90000;
    private readonly Dictionary<(uint, bool, float, uint), SkillTemplate> _basicSkills = new();

    private const float ChaseStandRatio = 0.8f;         // 추적 목적지를 대상 앞 사거리의 이 비율 지점으로 잡는다

    private readonly FieldZoneBase _zone;               // 대상 존
    private readonly MonsterData? _data;                // 몬스터 데이터
    private readonly MonsterSystemConfig _config;       // AI 튜닝값
    private readonly Random _rng;                       // 스폰/부활 위치용 난수 (존 ID로 시드해 재현 가능)
    private ulong _serial;                              // 몬스터 ID 발급 번호
    private readonly BossStatusRegistry _bossStatus = new();
    private readonly Dictionary<ulong, string> _persistentBossKeys = new();
    private readonly HashSet<ulong> _processedBossDeaths = new();
    private readonly List<(Monster Monster, ulong Due)> _restoredBosses = new();
    private bool _spawnAllCalled;

    public bool PersistBossDeath(ZoneEntity entity)
    {
        if (_persistentBossKeys.TryGetValue(entity.Id, out string? key))
        {
            if (!_processedBossDeaths.Add(entity.Id)) return false;
            uint delay = GetRespawnDelayMs(entity);
            if (delay != FieldZoneBase.NoRespawn)
            {
                try { BossRespawnStore.Save(key, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + delay); }
                catch (Exception ex) when (ex is System.IO.IOException || ex is UnauthorizedAccessException)
                {
                    LogManager.Error("[MonsterSystem] boss deadline save failed. zoneId={0}, entityId={1}, error={2}", _zone.ZoneId, entity.Id, ex.Message);
                    return false;
                }
            }
        }
        return true;
    }

    private void UpdateRestoredBosses()
    {
        for (int i = _restoredBosses.Count - 1; i >= 0; --i)
        {
            var pending = _restoredBosses[i];
            if (_zone.NowMs < pending.Due) continue;
            if (_zone.AddEntityBase(pending.Monster) == null)
            {
                _restoredBosses[i] = (pending.Monster, _zone.NowMs + 1000);
                continue;
            }
            _restoredBosses.RemoveAt(i);
            ++_monsterCount;
            _bossStatus.Respawned(pending.Monster.Id);
            _boss?.OnSpawned(pending.Monster);
        }
    }
    private int _monsterCount;                          // 존에 있는 AI 몬스터 수
    private readonly List<Monster> _active = new List<Monster>(256);    // AI 활성 몬스터 목록
    private uint _pathBudget;                           // 이번 틱에 남은 경로탐색 횟수
    private BossSystem? _boss;                          // 보스 시스템 (없으면 일반 몬스터만)
    private HeroData? _skills;                          // 스킬 데이터 (몬스터 스킬 조회용)
    private Monster? _alertSource;                         // AlertAllies 방문 상태 (존 스레드 전용)
    private ulong _alertTargetId, _alertNowMs;
    private uint _alertCount;
    private readonly Action<ZoneEntity> _alertFn;
    private ZoneEntity? _healSource;                        // OnHealedBy 방문 상태 (존 스레드 전용)
    private ulong _healTargetId;
    private long _healThreat;
    private readonly Action<ZoneEntity> _healFn;
    private readonly Action<ZoneEntity> _clearanceFn;
    private Vec2 _clearancePoint;
    private ulong _clearanceIgnore;
    private float _clearanceBest;
    // ML11H: synchronous zone-thread visitor; no per-query delegate allocation.
    private readonly Action<ZoneEntity> _segmentNeighborFn;
    private Vec2 _segmentStart, _segmentEnd;
    private ulong _segmentIgnore;
    private bool _segmentCrowded;
    private const float DistributedMoveClearance = 1.25f;
    // ML11I: zone-thread-only reservations for accepted movement commands.
    private readonly Dictionary<ulong, (Monster Owner, Vec2 Goal)> _moveReservations = new();
    private readonly List<ulong> _expiredReservations = new();
    // Rebuilt from live positions each tick; accepted commands update the index immediately.
    private const float ReservationCellSize = 8f;
    private readonly Dictionary<(int X, int Y), HashSet<ulong>> _reservationCells = new();
    private readonly Dictionary<ulong, (int X0, int Y0, int X1, int Y1)> _reservationBounds = new();
    private readonly HashSet<ulong> _wideReservations = new();
    // Bound idle bucket retention; active reservation cells are never limited.
    private const int MaxPooledReservationBuckets = 1024;
    private const int MaxPooledReservationBucketCapacity = 256;
    private readonly Stack<HashSet<ulong>> _reservationBucketPool = new();
    private readonly HashSet<ulong> _reservationCandidates = new();
    public ulong AiReservationCandidates { get; private set; }
    public int AiReservationCount => _moveReservations.Count;
    public int AiReservationCellCount => _reservationCells.Count;
    public ulong AiPeakThinkPerUpdate { get; private set; }
    public double AiMeanUpdateMicroseconds => AiUpdateCount == 0 ? 0d :
        AiUpdateTimestampTicks * (1000000d / Stopwatch.Frequency) / AiUpdateCount;

    private static (int X0, int Y0, int X1, int Y1) ReservationBounds(Vec2 a, Vec2 b)
    {
        float pad = DistributedMoveClearance;
        return ((int)MathF.Floor((MathF.Min(a.X, b.X) - pad) / ReservationCellSize),
                (int)MathF.Floor((MathF.Min(a.Y, b.Y) - pad) / ReservationCellSize),
                (int)MathF.Floor((MathF.Max(a.X, b.X) + pad) / ReservationCellSize),
                (int)MathF.Floor((MathF.Max(a.Y, b.Y) + pad) / ReservationCellSize));
    }

    private static bool WideReservation((int X0, int Y0, int X1, int Y1) b) =>
        ((long)b.X1 - b.X0 + 1) * ((long)b.Y1 - b.Y0 + 1) > 256;

    private void UnindexReservation(ulong id)
    {
        _wideReservations.Remove(id);
        if (!_reservationBounds.Remove(id, out var b)) return;
        for (int x = b.X0; x <= b.X1; ++x)
            for (int y = b.Y0; y <= b.Y1; ++y)
            {
                var key = (x, y);
                if (!_reservationCells.TryGetValue(key, out var bucket)) continue;
                bucket.Remove(id);
                if (bucket.Count == 0)
                {
                    _reservationCells.Remove(key);
                    if (_reservationBucketPool.Count < MaxPooledReservationBuckets &&
                        bucket.EnsureCapacity(0) <= MaxPooledReservationBucketCapacity)
                        _reservationBucketPool.Push(bucket);
                }
            }
    }

    private void IndexReservation(ulong id, Vec2 start, Vec2 goal)
    {
        var b = ReservationBounds(start, goal);
        if (WideReservation(b)) { _wideReservations.Add(id); return; }
        _reservationBounds[id] = b;
        for (int x = b.X0; x <= b.X1; ++x)
            for (int y = b.Y0; y <= b.Y1; ++y)
            {
                var key = (x, y);
                if (!_reservationCells.TryGetValue(key, out var bucket))
                {
                    bucket = _reservationBucketPool.Count == 0 ? new HashSet<ulong>() : _reservationBucketPool.Pop();
                    _reservationCells.Add(key, bucket);
                }
                bucket.Add(id);
            }
    }

    private void RemoveReservation(ulong id)
    {
        _moveReservations.Remove(id);
        UnindexReservation(id);
    }

    public ulong AiReservationReindexes { get; private set; }

    private void RefreshReservationIndex()
    {
        // Movement has already been updated on the zone thread.
        foreach (var entry in _moveReservations)
        {
            ulong id = entry.Key;
            var bounds = ReservationBounds(entry.Value.Owner.Pos, entry.Value.Goal);
            bool wide = WideReservation(bounds);
            if (wide ? _wideReservations.Contains(id) :
                _reservationBounds.TryGetValue(id, out var previous) && previous == bounds)
                continue;
            UnindexReservation(id);
            IndexReservation(id, entry.Value.Owner.Pos, entry.Value.Goal);
            ++AiReservationReindexes;
        }
    }
    private readonly Dictionary<ulong, ulong> _crowdRetry = new();
    private readonly Dictionary<ulong, (float Side, ulong Until)> _avoidSide = new();
    public ulong AiReservationConflicts { get; private set; }
    public ulong AiCrowdWaits { get; private set; }

    private void PruneMoveReservations()
    {
        _expiredReservations.Clear();
        foreach (var entry in _moveReservations)
            if (!entry.Value.Owner.IsAlive || !entry.Value.Owner.IsMoving)
                _expiredReservations.Add(entry.Key);
        foreach (ulong id in _expiredReservations) RemoveReservation(id);
    }

    private readonly Dictionary<ulong, (float Best, ulong Since)> _returnProgress = new();
    public ulong AiReturnRecoveries { get; private set; }

    private void ReleaseMoveReservation(ulong id)
    {
        RemoveReservation(id);
        _crowdRetry.Remove(id);
        _avoidSide.Remove(id);
        _returnProgress.Remove(id);
    }

    // ML11J: optional live comparison against the original full scan.
    public bool AiDiagnosticsEnabled { get; set; } = false;
    public ulong AiReservationAuditMismatches { get; private set; }
    public ulong AiReservationInvariantFailures { get; private set; }
    private ulong _nextAiDiagnosticMs;

    private bool ReservationCrowded(Monster monster, Vec2 goal)
    {
        bool indexed = ReservationCrowdedIndexed(monster, goal);
        if (!AiDiagnosticsEnabled) return indexed;
        bool full = false;
        foreach (var entry in _moveReservations)
        {
            if (entry.Key == monster.Id || !entry.Value.Owner.IsAlive || !entry.Value.Owner.IsMoving) continue;
            if (ReservationConflict(monster.Pos, goal, entry.Value.Owner.Pos, entry.Value.Goal))
            { full = true; break; }
        }
        if (indexed != full) ++AiReservationAuditMismatches;
        return indexed || full; // conservative fallback in diagnostic mode
    }

    private static bool ReservationConflict(Vec2 start, Vec2 goal, Vec2 otherStart, Vec2 otherGoal)
    {
        float limit = DistributedMoveClearance * DistributedMoveClearance;
        return Vec2.DistanceSq(goal, otherGoal) < limit
            || PointSegmentDistanceSq(otherGoal, start, goal) < limit
            || PointSegmentDistanceSq(goal, otherStart, otherGoal) < limit
            || SegmentsCross(start, goal, otherStart, otherGoal);
    }

    private bool ReservationCrowdedIndexed(Monster monster, Vec2 goal)
    {
        var bounds = ReservationBounds(monster.Pos, goal);
        _reservationCandidates.Clear();
        if (WideReservation(bounds))
            _reservationCandidates.UnionWith(_moveReservations.Keys);
        else
        {
            _reservationCandidates.UnionWith(_wideReservations);
            for (int x = bounds.X0; x <= bounds.X1; ++x)
                for (int y = bounds.Y0; y <= bounds.Y1; ++y)
                    if (_reservationCells.TryGetValue((x, y), out var bucket))
                        _reservationCandidates.UnionWith(bucket);
        }
        foreach (ulong id in _reservationCandidates)
        {
            if (id == monster.Id || !_moveReservations.TryGetValue(id, out var other)
                || !other.Owner.IsAlive || !other.Owner.IsMoving) continue;
            ++AiReservationCandidates;
            if (ReservationConflict(monster.Pos, goal, other.Owner.Pos, other.Goal))
            {
                ++AiReservationConflicts;
                return true;
            }
        }
        return false;
    }

    private void AuditReservationIndex(ulong nowMs)
    {
        if (!AiDiagnosticsEnabled || nowMs < _nextAiDiagnosticMs) return;
        _nextAiDiagnosticMs = nowMs + 10000UL;
        ulong failures = 0;
        foreach (var entry in _moveReservations)
        {
            ulong id = entry.Key;
            var b = ReservationBounds(entry.Value.Owner.Pos, entry.Value.Goal);
            if (!entry.Value.Owner.IsAlive || !entry.Value.Owner.IsMoving) ++failures;
            if (WideReservation(b))
            {
                if (!_wideReservations.Contains(id) || _reservationBounds.ContainsKey(id)) ++failures;
                continue;
            }
            if (_wideReservations.Contains(id) || !_reservationBounds.TryGetValue(id, out var stored) || stored != b)
                ++failures;
            for (int x = b.X0; x <= b.X1; ++x)
                for (int y = b.Y0; y <= b.Y1; ++y)
                    if (!_reservationCells.TryGetValue((x, y), out var bucket) || !bucket.Contains(id)) ++failures;
        }
        foreach (var cell in _reservationCells)
            foreach (ulong id in cell.Value)
                if (!_moveReservations.ContainsKey(id) || !_reservationBounds.TryGetValue(id, out var b)
                    || cell.Key.X < b.X0 || cell.Key.X > b.X1 || cell.Key.Y < b.Y0 || cell.Key.Y > b.Y1) ++failures;
        foreach (ulong id in _wideReservations)
            if (!_moveReservations.ContainsKey(id)) ++failures;
        foreach (ulong id in _reservationBounds.Keys)
            if (!_moveReservations.ContainsKey(id)) ++failures;
        AiReservationInvariantFailures += failures;
        Console.WriteLine(FormattableString.Invariant($"[MonsterAI] zone={_zone.ZoneId} active={_active.Count} reservations={AiReservationCount} cells={AiReservationCellCount} reindexes={AiReservationReindexes} meanUs={AiMeanUpdateMicroseconds:F2} peakThink={AiPeakThinkPerUpdate} notDue={AiNotDueCount} emptyTarget={AiEmptyTargetCount} emptyActive={AiEmptyActiveUpdates} candidates={AiReservationCandidates} conflicts={AiReservationConflicts} waits={AiCrowdWaits} auditMismatch={AiReservationAuditMismatches} invariantFailures={AiReservationInvariantFailures}"));
    }

    // Proper interior crossing; endpoint clearance is handled separately.
    private static bool SegmentsCross(Vec2 a, Vec2 b, Vec2 c, Vec2 d)
    {
        float abx = b.X - a.X, aby = b.Y - a.Y;
        float cdx = d.X - c.X, cdy = d.Y - c.Y;
        float acx = c.X - a.X, acy = c.Y - a.Y;
        float denominator = abx * cdy - aby * cdx;
        if (MathF.Abs(denominator) < 1e-6f) return false;
        float t = (acx * cdy - acy * cdx) / denominator;
        float u = (acx * aby - acy * abx) / denominator;
        return t > 0f && t < 1f && u > 0f && u < 1f;
    }

    private static float PointSegmentDistanceSq(Vec2 p, Vec2 a, Vec2 b)
    {
        float dx = b.X - a.X, dy = b.Y - a.Y;
        float lengthSq = dx * dx + dy * dy;
        if (lengthSq < 1e-6f) return Vec2.DistanceSq(p, a);
        float t = Math.Clamp(((p.X - a.X) * dx + (p.Y - a.Y) * dy) / lengthSq, 0f, 1f);
        float x = p.X - a.X - t * dx, y = p.Y - a.Y - t * dy;
        return x * x + y * y;
    }

    private bool CommitDistributedMove(Monster monster, Vec2 goal)
    {
        // ML11K5: retain an already active, equivalent movement command.
        if (monster.IsMoving && _moveReservations.TryGetValue(monster.Id, out var active)
            && Vec2.DistanceSq(active.Goal, goal) <= .0625f)
            return true;
        if (!_zone.MoveEntity(monster, goal)) return false;
        UnindexReservation(monster.Id);
        _moveReservations[monster.Id] = (monster, goal);
        IndexReservation(monster.Id, monster.Pos, goal);
        _crowdRetry.Remove(monster.Id);
        return true;
    }

    // Zone-thread counters; read on the owning zone thread.
    public ulong AiUpdateCount { get; private set; }
    public ulong AiThinkCount { get; private set; }
    public ulong AiNotDueCount { get; private set; }
    public ulong AiEmptyTargetCount { get; private set; }
    public ulong AiEmptyActiveUpdates { get; private set; }
    public ulong AiClearanceQueries { get; private set; }
    public ulong AiPathSearchCount { get; private set; }
    public long AiUpdateTimestampTicks { get; private set; }

    private readonly List<Vec2> _pathScratch = new List<Vec2>();        // 경로탐색 결과 작업 공간

    /// <param name="zone">몬스터를 배치하고 구동할 존 (이 객체보다 오래 살아야 함)</param>
    /// <param name="data">몬스터 데이터 (null이면 몬스터 없이 동작)</param>
    public MonsterSystem(FieldZoneBase zone, MonsterData? data, MonsterSystemConfig config)
    {
        _clearanceFn = ClearanceVisit;
        _segmentNeighborFn = SegmentNeighborVisit;
        _alertFn = AlertVisit;
        _healFn = HealVisit;
        _zone = zone;
        _data = data;
        _config = config.Clone();
        _rng = new Random(unchecked((int)zone.ZoneId));
        if (_config.ThinkIntervalMs < 1)
            _config.ThinkIntervalMs = 1;
    }

    /// <summary>보스 시스템을 붙인다 (null이면 뗀다). 존 구동 전에 한 번 호출한다.</summary>
    public void SetBossSystem(BossSystem? boss) => _boss = boss;

    /// <summary>몬스터 스킬(MonsterTemplate.SkillId)을 찾을 스킬 데이터를 붙인다. 스킬을 쓰는 몬스터가 있으면 존 구동 전에 반드시 호출한다(Validate가 확인).</summary>
    public void SetSkillData(HeroData? skills) => _skills = skills;

    public MonsterData? Data => _data;

    /// <summary>존에 있는 AI 몬스터 수.</summary>
    public int MonsterCount => _monsterCount;

    /// <summary>AI 활성 몬스터 수.</summary>
    public int ActiveCount => _active.Count;

    // Zone-thread only. Includes encounters outside player AOI.
    public ulong BossStatusRevision => _bossStatus.Revision;
    public BossStatus[] GetBossStatuses() => _bossStatus.Snapshot(_zone.NowMs);

    private static string F1(float v) => v.ToString("F1", CultureInfo.InvariantCulture);

    /// <summary>
    /// 이 존의 스폰 테이블이 존 설정과 맞는지 검사한다. (데이터 자체의 검사는 MonsterData.Validate)
    /// AI 튜닝값 범위, 스폰 중심이 존 영역 안이고 장애물 밖, 스폰 테이블에 나오는 템플릿 검사(ValidateTemplate).
    /// 첫 오류에서 멈추지 않고 모아서 한 번에 돌려준다(최대 16개).
    /// </summary>
    /// <param name="opponentMaxSpeed">몬스터와 맞붙는 상대(플레이어)가 가질 수 있는 최고 이동 속도 (units/sec). 모르면 0</param>
    public bool Validate(out string error, float opponentMaxSpeed = 0.0f)
    {
        List<string> errors = new List<string>();

        if (!(_config.EngageRatio > 0.0f && _config.EngageRatio <= 1.0f) || !(_config.RepathDistance > 0.0f))
            errors.Add("monster system config: engageRatio must be in (0, 1] and repathDistance > 0");

        if (_config.PathSearchesPerTick < 1 || _config.PathMaxNodes < 1)
            errors.Add("monster system config: pathSearchesPerTick and pathMaxNodes must be >= 1");

        if (_data != null)
        {
            ulong totalCount = 0;
            bool overLimitReported = false;
            HashSet<uint> checkedTemplates = new HashSet<uint>();

            IReadOnlyList<SpawnEntry> spawns = _data.Spawns;
            for (int i = 0; i < spawns.Count; ++i)
            {
                SpawnEntry s = spawns[i];
                if (s.ZoneId != _zone.ZoneId)
                    continue;

                totalCount += s.Count;
                if (totalCount > _config.MaxMonsters && !overLimitReported)
                {
                    overLimitReported = true;
                    errors.Add($"zone {s.ZoneId}: total spawn count exceeds the configured limit {_config.MaxMonsters} (reached at spawn[{i}])");
                }

                MonsterTemplate? tmpl = _data.FindMonster(s.MonsterId);
                if (tmpl == null)
                {
                    errors.Add($"spawn[{i}] zone {s.ZoneId}: unknown monster id {s.MonsterId}");
                    continue;
                }

                Vec2 center = new Vec2 { X = s.X, Y = s.Y };
                if (!_zone.IsInBounds(center))
                    errors.Add($"spawn[{i}] zone {s.ZoneId}: center ({F1(s.X)}, {F1(s.Y)}) of monster {s.MonsterId} is outside the zone bounds");
                else if (_zone.IsBlocked(center))
                    errors.Add($"spawn[{i}] zone {s.ZoneId}: center ({F1(s.X)}, {F1(s.Y)}) of monster {s.MonsterId} is inside an obstacle");

                if (checkedTemplates.Add(tmpl.Id))
                    ValidateTemplate(tmpl, opponentMaxSpeed, errors);
            }
        }

        return JoinErrors(errors, out error);
    }

    /// <summary>
    /// 몬스터 템플릿 하나가 이 존의 AOI 시야 안에서 동작하는지 검사하고, 문제를 errors에 덧붙인다.
    /// 선공 감지 거리/도움 요청 거리/기본 공격 판정 거리(사거리 + 허용 오차 + 이동 지연 보정)가 AOI 최소 보장 시야 이하여야 하고,
    /// 몬스터 스킬은 스킬 데이터가 있고 적 대상의 비투사체 스킬이며 시전 거리 + 효과 반경이 시야 안이어야 한다.
    /// </summary>
    /// <returns>문제가 없으면 true</returns>
    public bool ValidateTemplate(MonsterTemplate tmpl, float opponentMaxSpeed, List<string> errors)
    {
        int before = errors.Count;
        float viewRange = _zone.GetGuaranteedViewRange();
        float buffMul = MaxSpeedBuffMultiplier();
        float reachSpeed = Math.Max((_data?.MaxMoveSpeed(tmpl) ?? tmpl.Speed) * buffMul, opponentMaxSpeed);
        float maxRange = _data?.MaxAttackRange(tmpl) ?? tmpl.Stats.AttackRange;

        if (tmpl.AggroRange > viewRange)
            errors.Add($"monster {tmpl.Id}: aggroRange {F1(tmpl.AggroRange)} exceeds the guaranteed AOI view range {F1(viewRange)}");

        if (!_zone.IsAttackRangeSupported(maxRange, reachSpeed))
            errors.Add($"monster {tmpl.Id}: attack reach (range {F1(maxRange)}) exceeds the guaranteed AOI view range {F1(viewRange)}");

        if (tmpl.AssistRange > viewRange)
            errors.Add($"monster {tmpl.Id}: assistRange {F1(tmpl.AssistRange)} exceeds the guaranteed AOI view range {F1(viewRange)}");

        if (tmpl.SkillId != 0)
        {
            SkillTemplate? skill = _skills?.FindSkill(tmpl.SkillId);
            if (skill == null)
                errors.Add($"monster {tmpl.Id}: unknown skill id {tmpl.SkillId} (skill data missing?)");
            else if (skill.Target != ESkillTarget.Enemy || skill.ProjectileSpeed > 0.0f)
                errors.Add($"monster {tmpl.Id}: skill {tmpl.SkillId} must target enemies and must not be a projectile");
            else if (skill.MpCost != 0)
                errors.Add($"monster {tmpl.Id}: skill {tmpl.SkillId} must not cost MP (monsters have no MP)");
            else if (!_zone.IsAttackRangeSupported(skill.Range + skill.Radius, reachSpeed))
                errors.Add($"monster {tmpl.Id}: skill {tmpl.SkillId} reach (range + radius {F1(skill.Range + skill.Radius)}) exceeds the guaranteed AOI view range {F1(viewRange)}");
        }

        return errors.Count == before;
    }

    /// <summary>오류 목록을 줄바꿈으로 이어 붙인다. 많으면 앞의 16개만 적고 나머지 수를 덧붙인다.</summary>
    /// <returns>목록이 비었으면 true (검증 통과)</returns>
    public static bool JoinErrors(List<string> errors, out string error)
    {
        error = string.Empty;
        if (errors.Count == 0)
            return true;

        const int MaxReportedErrors = 16;
        StringBuilder sb = new StringBuilder();
        for (int i = 0; i < errors.Count && i < MaxReportedErrors; ++i)
        {
            if (i != 0)
                sb.Append('\n');
            sb.Append(errors[i]);
        }

        if (errors.Count > MaxReportedErrors)
            sb.Append("\n(+").Append(errors.Count - MaxReportedErrors).Append(" more)");

        error = sb.ToString();
        return false;
    }

    /// <summary>스킬 데이터의 이동속도 버프 최대치를 배율로 바꾼다. (스킬 데이터가 없으면 1)</summary>
    private float MaxSpeedBuffMultiplier() => 1.0f + (float)(_skills != null ? _skills.GetMaxSpeedBuffPercent() : 0) * 0.01f;

    /// <summary>이 존의 스폰 테이블에 나오는 몬스터가 낼 수 있는 가장 빠른 이동 속도(템플릿 속도 + 이동속도 버프 최대치). 스폰이 없으면 0.</summary>
    public float GetMaxSpawnSpeed()
    {
        float maxSpeed = 0.0f;
        if (_data == null)
            return maxSpeed;

        float buffMul = MaxSpeedBuffMultiplier();

        IReadOnlyList<SpawnEntry> spawns = _data.Spawns;
        for (int i = 0; i < spawns.Count; ++i)
        {
            if (spawns[i].ZoneId != _zone.ZoneId)
                continue;

            MonsterTemplate? tmpl = _data.FindMonster(spawns[i].MonsterId);
            if (tmpl != null)
                maxSpeed = Math.Max(maxSpeed, _data.MaxMoveSpeed(tmpl) * buffMul);
        }

        return maxSpeed;
    }

    /// <summary>이 존의 스폰 테이블대로 몬스터를 모두 배치한다. 존 구동 전(또는 존 스레드)에서 한 번 호출한다. 최초 위치는 스폰 중심 반경 안의 무작위 지점이다.</summary>
    /// <returns>배치된 몬스터 수</returns>
    public uint SpawnAll()
    {
        if (_spawnAllCalled) return (uint)(_monsterCount + _restoredBosses.Count);
        _spawnAllCalled = true;
        if (_data == null)
            return 0;

        uint spawned = 0;
        var slots = new Dictionary<string, uint>();
        // Separate deterministic stream: spreading fixed homes must not consume level/grade RNG.
        var spreadRng = new Random(unchecked((int)(0x074B3A29u ^ _zone.ZoneId)));
        ulong expected = 0;
        IReadOnlyList<SpawnEntry> spawns = _data.Spawns;
        for (int n = 0; n < spawns.Count; ++n)
        {
            SpawnEntry s = spawns[n];
            if (s.ZoneId != _zone.ZoneId)
                continue;

            MonsterTemplate? tmpl = _data.FindMonster(s.MonsterId);
            if (tmpl == null)
                continue;

            expected += s.Count;

            Vec2 anchor = new Vec2 { X = s.X, Y = s.Y };

            for (uint i = 0; i < s.Count; ++i)
            {
                Vec2 pos = _zone.ZoneId == 1 && s.MonsterId != 101
                    ? (s.Count == 1 && s.Radius <= 2f && !Zone1Protected(anchor) && _zone.IsWalkable(anchor)
                        ? anchor : PickSeparatedPoint(anchor, s.Radius, 0, anchor))
                    : PickFreePoint(anchor, s.Radius);

                // Fixed small-radius Zone1 rows previously produced repeated geometric arrangements.
                // Keep the authored row (and boss persistence key) intact; relocate only the
                // ordinary field monster's runtime anchor, so idle/return/respawn agree.
                Vec2 homeAnchor = anchor;
                if (_zone.ZoneId == 1 && s.MonsterId != 101 && s.Radius <= 2f
                    && (s.GradeChancePermille == 0 || s.Grade < (uint)MonsterGrade.Elite)
                    && _data.ResolveGrade(s.MonsterId, 0) != MonsterGrade.Boss
                    && TrySpreadFieldHome(spreadRng, anchor, pos, out Vec2 spread))
                {
                    pos = spread;
                    homeAnchor = spread;
                }

                uint level = (uint)_rng.Next((int)s.MinLevel, (int)s.MaxLevel + 1);
                uint selected = s.GradeChancePermille > 0 && _rng.Next(1000) < s.GradeChancePermille ? s.Grade : 0u;
                MonsterGrade grade = _data.ResolveGrade(tmpl.Id, selected);
                Monster monster = new Monster(MonsterIds.Base | ++_serial, tmpl, this, homeAnchor, s.Radius, _data.FindGradedStat(tmpl.Id, level, grade) ?? throw new InvalidOperationException("Missing graded spawn stats"), grade);
                monster.SpawnRespawnMs = s.RespawnMs != 0 ? s.RespawnMs : FixedGradeRespawn(s, grade);
                monster.SetSpawnPos(pos);
                monster._home = pos;

                if (s.GradeChancePermille == 1000 &&
                    (grade == MonsterGrade.Rare || grade == MonsterGrade.MiniBoss || grade == MonsterGrade.Boss))
                {
                    string group = FormattableString.Invariant($"{s.ZoneId}:{s.MonsterId}:{s.X:R}:{s.Y:R}:{s.Radius:R}:{s.Grade}");
                    slots.TryGetValue(group, out uint slot);
                    slots[group] = slot + 1;
                    string key = BossRespawnStore.Key(group, slot);
                    _persistentBossKeys.Add(monster.Id, key);
                    long remaining = BossRespawnStore.Remaining(key);
                    if (remaining > 0)
                    {
                        uint delay = (uint)Math.Min(remaining, (long)uint.MaxValue - 1);
                        _bossStatus.Register(monster);
                        _bossStatus.Died(monster.Id, _zone.NowMs, delay);
                        _restoredBosses.Add((monster, _zone.NowMs + delay));
                        ++spawned;
                        continue;
                    }
                }

                if (_zone.AddEntityBase(monster) != null)
                {
                    ++spawned;
                    ++_monsterCount;

                    _bossStatus.Register(monster);
                    _boss?.OnSpawned(monster);
                }
                else
                {
                    _persistentBossKeys.Remove(monster.Id);
                    LogManager.Error("[MonsterSystem] spawn failed. zoneId={0}, monsterId={1}, pos=({2}, {3})", _zone.ZoneId, s.MonsterId, pos.X, pos.Y);
                }
            }
        }

        if (spawned != expected)
            LogManager.Error("[MonsterSystem] spawned fewer monsters than the spawn table. zoneId={0}, expected={1}, spawned={2}", _zone.ZoneId, expected, spawned);

        return spawned;
    }

    /// <summary>
    /// 보스가 부르는 몬스터를 만들어 존에 배치한다. 소환수는 부활하지 않고(보스가 리셋/사망하면 사라짐),
    /// 스폰 지점이 곧 복귀 지점이며, 지정한 대상에게 위협을 두고 바로 사고를 시작한다.
    /// </summary>
    /// <param name="threatTargetId">처음부터 노릴 대상 (0이면 없음)</param>
    /// <returns>소환수, 템플릿이 없거나 존에 등록하지 못했으면 null</returns>
    public Monster? SpawnSummon(uint monsterId, Vec2 center, float spreadRadius, ulong ownerId, ulong threatTargetId)
    {
        MonsterTemplate? tmpl = _data?.FindMonster(monsterId);
        if (tmpl == null)
            return null;

        Vec2 pos = PickFreePoint(center, spreadRadius);

        MonsterGrade grade = _data!.ResolveGrade(tmpl.Id, 0);
        Monster monster = new Monster(MonsterIds.Base | ++_serial, tmpl, this, pos, 0.0f, _data.FindGradedStat(tmpl.Id, tmpl.Level, grade) ?? throw new InvalidOperationException("Missing graded summon stats"), grade);
        monster.SetSpawnPos(pos);
        monster._home = pos;
        monster._summoned = true;
        monster._ownerId = ownerId;

        if (_zone.AddEntityBase(monster) == null)
        {
            LogThrottle.Error("monster.summon-failed", 1000, "[MonsterSystem] summon failed. zoneId={0}, monsterId={1}, ownerId={2}", _zone.ZoneId, monsterId, ownerId);
            return null;
        }

        ++_monsterCount;

        if (threatTargetId != 0)
            monster.AddThreat(threatTargetId, 1);

        Activate(monster);
        monster._nextThinkMs = _zone.NowMs;
        return monster;
    }

    /// <summary>매 틱 호출한다. 활성 몬스터 중 사고 시각이 된 것만 사고한다. 이동 갱신이 끝난 뒤에 호출해야 한다.</summary>
    public void Update()
    {
        long started = Stopwatch.GetTimestamp();
        ++AiUpdateCount;
        ulong thinkBefore = AiThinkCount;
        try
        {
            UpdateRestoredBosses();
            ulong nowMs = _zone.NowMs;
            _pathBudget = _config.PathSearchesPerTick;
            if (_moveReservations.Count != 0)
            {
                PruneMoveReservations();
                RefreshReservationIndex();
            }
            AuditReservationIndex(nowMs);

            if (_active.Count == 0)
            {
                ++AiEmptyActiveUpdates;
                return;
            }

            ulong interval = _config.ThinkIntervalMs;
            for (int i = 0; i < _active.Count;)
            {
                Monster monster = _active[i];
                if (nowMs < monster._nextThinkMs)
                {
                    ++AiNotDueCount;
                    ++i;
                    continue;
                }

                // Keep a stable ID phase for idle distributed monsters, without catch-up loops.
                if (UsesDistributedHome(monster) && monster.State == MonsterState.Idle)
                {
                    ulong phase = monster.Id % interval;
                    ulong delay = (phase + interval - nowMs % interval) % interval;
                    monster._nextThinkMs = nowMs + (delay == 0 ? interval : delay);
                }
                else monster._nextThinkMs = nowMs + interval;
                ++AiThinkCount;
                Think(monster, nowMs);

                // 사고 중 스스로 비활성화되면 swap-remove로 i번 자리에 다른 몬스터가 들어오므로 i를 올리지 않는다.
                if (i < _active.Count && ReferenceEquals(_active[i], monster))
                    ++i;
            }
        }
        finally
        {
            AiUpdateTimestampTicks += Stopwatch.GetTimestamp() - started;
            AiPeakThinkPerUpdate = Math.Max(AiPeakThinkPerUpdate, AiThinkCount - thinkBefore);
        }
    }

    /// <summary>몬스터를 활성 목록에 올린다. 이미 올라 있거나 죽었으면 무시한다. 첫 사고 시각은 몬스터 ID로 분산해 한 틱에 사고가 몰리지 않게 한다.</summary>
    public void Activate(Monster monster)
    {
        if (monster._active || !monster.IsAlive)
            return;

        monster._active = true;
        monster._activeIdx = _active.Count;
        monster._nextThinkMs = _zone.NowMs + (monster.Id % _config.ThinkIntervalMs);
        _active.Add(monster);
    }

    private void Deactivate(Monster monster)
    {
        ReleaseMoveReservation(monster.Id);
        if (!monster._active)
            return;

        int idx = monster._activeIdx;
        Monster last = _active[_active.Count - 1];
        _active[idx] = last;
        last._activeIdx = idx;
        _active.RemoveAt(_active.Count - 1);

        monster._active = false;
        monster._activeIdx = 0;
    }

    private void Think(Monster monster, ulong nowMs)
    {
        if (!monster.IsAlive)
        {
            Deactivate(monster);
            return;
        }

        // 기절한 동안은 움직이지도 공격하지도 않는다. 이동 실패로 대상을 놓치지 않도록 사고 자체를 건너뛴다.
        if (_zone.IsStunned(monster))
            return;

        switch (monster._state)
        {
            case MonsterState.Idle: ThinkIdle(monster, nowMs); break;
            case MonsterState.Chase: ThinkChase(monster, nowMs); break;
            case MonsterState.Return: ThinkReturn(monster); break;
        }
    }

    /// <summary>대기 상태 사고. 어그로 표에 대상이 있으면 추적을 시작하고, 없으면 선공 대상을 찾는다. 시야에 플레이어가 없으면 비활성화한다.</summary>
    // ML11G: only individually assigned Zone1 field monsters use fixed homes.
    private bool UsesDistributedHome(Monster monster) => _zone.ZoneId == 1
        && !monster.IsSummoned && monster.Template.Id != 101 && monster._boss == null
        && monster.SpawnRadius <= 2f;

    private void ThinkIdle(Monster monster, ulong nowMs)
    {
        ZoneEntity? target = PickTarget(monster);

        if (target == null && monster.Template.AggroRange > 0.0f && nowMs >= monster._noAggroUntilMs)
        {
            target = FindAggroCandidate(monster);
            if (target != null)
            {
                monster.AddThreat(target.Id, 1);
                AlertAllies(monster, target.Id);
            }
        }

        if (target != null)
        {
            monster._state = MonsterState.Chase;
            monster._targetId = target.Id;
            monster._lastTargetPos.X = float.PositiveInfinity;      // 첫 추적은 반드시 이동 명령을 내리게 한다
            ThinkChase(monster, nowMs);
            return;
        }

        if (monster._nearPlayers == 0)
            Deactivate(monster);
        else if (_zone.ZoneId == 1 && !monster.IsSummoned && monster.Template.Id != 101
            && !monster.IsMoving && !_zone.IsRooted(monster)
            && nowMs >= monster._noAggroUntilMs
            && (nowMs / 1000 + monster.Id % 7) % 7 == 0)
        {
            bool distributed = UsesDistributedHome(monster);
            Vec2 goal = RandomPointInDisc(distributed ? monster.Anchor : monster._home, distributed ? 1.5f : 3f);
            if (InEncounter(monster, goal) && _zone.IsWalkable(goal)
                && NeighborClearance(goal, monster.Id) >= (distributed ? 36f : 9f))
                StepToward(monster, goal);
        }
    }

    /// <summary>
    /// 추적 상태 사고. 추적 한계를 넘었거나 대상이 없으면 복귀하고, 교전 거리면 정지해 공격하며,
    /// 아니면 대상 쪽으로 이동 명령을 낸다. 대상이 크게 움직였을 때만 이동 명령을 다시 낸다.
    /// </summary>
    // Zone1 encounter discs: fixed anchor, independent of random respawn home.
    private bool InEncounter(Monster monster, Vec2 pos)
    {
        if (_zone.ZoneId != 1 || monster.IsSummoned)
            return true;
        float radius = monster.Template.Id == 101 ? 18f : MathF.Min(17f, monster.SpawnRadius + 3f);
        return Vec2.DistanceSq(pos, monster.Anchor) <= radius * radius
            && (monster.Template.Id == 101 || !Zone1Protected(pos));
    }

    // H11: generated from Zone1 tile id 3 (dirt). Regenerate when roads change.
    private static readonly byte[] Zone1Roads = Convert.FromBase64String(
        "AAAAAAAAAAAAAAAAAAAAeAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAOABAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAACABwAAAAAAAAAAAAAA" +
        "AAAAAAAAAAAAAAAAAAAAAAAAAB4AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAB4AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA4AEAAAAAAAAA" +
        "AAAAAAAAAAAAAAAAAAAAAAAAAAAAgI8HAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAD/3gAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA/gMfAAAA" +
        "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAPwP/AMAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAADwB4AfAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA4AMA" +
        "8AEAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAMADAAAPAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAACABwAAeAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA" +
        "gAcAAIADAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAPAAAAHAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAHgAAAOABAAAAAAAAAAAAAAAAAAAAAAAAAAAA" +
        "AAAAADwAAAAADwAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAD4AAAAAHwAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA4AEAAADgAQAAAAAAAAAAAAAAAAAAAADA" +
        "AwDwAAAAAMADAAAAAA8AAAAAAAAAAAAAAAAAAAAAAA4AgAcAAAAADwAAAAA8AAAAAAAAAAAAAAAAAAAAAAA4AAA8AAAAABwAAAAA4AAAAAAAAAAAAAAAAAAA" +
        "AAAA4AAA8AAAAAB4AAAAAIADAAAAAAAAAAAAAAAAAAAAAIADAIAHAAAA4AEAAAAADgAAAAAAAAAAAAAABAAAAAAADgAAPAAAAIADAAAAADAAAAAAAAAAAAAA" +
        "ABgAAAAAADgAAOABAAAADwAAAADAAQAAAAAAAAAAAABwAAAAAADgAAAABwAAADwAAAAAAAcAAAAAAAAAAAAA4AEAAAAAgAMAABwAAADwAAAAAAAcAAAAAAAA" +
        "AAAAAMAHAAAAAAAeAABgAAAAwAMAAAAAcAAAAAAAAAAAAACAHwAAAAAAeAAAAAEAAAAPAAAAAMABAAAAAAAAAAAAAH8AAAAAAOABAAAAAAAAPAAAAAAABwAA" +
        "AAAAAAAAAAD8AAAAAACABwAAAAAAAOAAAAAAABwAAAAAAAAAAAAA8AEAAAAAABwAAAAAAACAAwAAAABwAAAAAAAAAAAAAPADAAAAAABwAAAAAAAAAA4AAAAA" +
        "wAEAAAAAAAAAAAD8AwAAAAAAwAEAAAAAAAA4AAAAAAAHAAAAAAAAAAAA/AUAAAAAAAAHAAAAAAAAwAAAAAAADAAAAAAAAAAAAPgBAAAAAAAAHAAAAAAAAAAH" +
        "AAAAADgAAAAAAAAAAAD8AQAAAAAAAPAAAAAAAAAAHAAAAADgAAAAAAAAAAAA/wEAAAAAAADAAwAAAAAAAGAAAAAAgAEAAAAAAAAAAP8BAAAAAAAAAA4AAAAA" +
        "AACAAwAAAAAHAAAAAAAAAOD/AAAAAAAAAAA4AAAAAAAAAA4AAAAAHAAAAAAAAADg/wMAAAAAAAAA4AAAAAAAAABwAAAAADgAAAAAAAAAgP8AAAAAAAAAAIAD" +
        "AAAAAAAAgAMAAABwAAAAAAAAAAAeAAAAAAAAAAAADgAAAAAAAAAOAAAAwAEAAAAAAAAAOAAAAAAAAAAAAHgAAAAAAAAAcAAAAIADAAAAAAAAAAAAAAAAAAAA" +
        "AADgAQAAAAAAAIADAAAABwDAB3gAAAAAAAAAAAAAAAAAAAcAAAAAAAAAHAAAAA4AwH/8AQAAAAAAAAAAAAAAAAAcAAAAAAAAAOABAAAeAID//wcAAAAAAAAA" +
        "AAAAAAAA8AAAAAAAAAAADwAAPAAA/v8fAAAAAAAAAAAAAAAAAMADAAAAAAAAAPgAAHwAAPj/DwAAAAAAAAAAAAAAAAAADgAAAAAAAACAHwD+AAD8/wAAAAAA" +
        "AAAAAAAAAAAAADgAAAAAAAAAAPwD/wAA/v8DAAAAAAAAAAAAAAAAAADgAQAAAAAAAACAD/wBAP/9BwAAAAAAAAAAAAAAAAAAAAcAAAAAAAAAALA3AAD8wAcA" +
        "AAAAAAAAAAAAAAAAAAAcAAAAAAAAAAAAHgAAcAAAAAAAAAAAAAAAAAAAAAAA8AAAAAAAAAAAAHgAgH8AAAAAAAAAAAAAAAAAAAAAAMADAAAAAAAAAADgAQA+" +
        "AAAAAAAAAAAAAAAAAAAAAAAADgAAAAAAAAAAgAcAGAAAAAAAAAAAAAAAAAAAAAAAAHgAAAAAAAAAAAAeAAAAAAAAAAAAAAAAAAAAAAAAAADgAQAAAAAAAAAA" +
        "eAAAAAAAAAAAAAAAAAAAAAAAAAAAAAcAAAAAAAAAAOABAAAAAAAAAAAAAAAAAAAAAAAAAAA8AAAAAAAAAACABwAAAAAAAAAAAAAAAAAAAAAAAAAA4AAAAAAA" +
        "AAAAAB4AAAAAAAAAAAAAAAAAAAAAAAAAAIADAAAAAAAAAAB4AAAAAAAAAAAAAAAAAAAAAAAAAAAAHAAAAAAAAAAA4AEAAAAAAAAAAAAAAAAAAAAAAAAAAHAA" +
        "AAAAAAAAAIAHAAAAAAAAAAAAAAAAAAAAAAAAAADAAwAAAAAAAAAAHgAAAAAAAAAAAAAAAAAAAAAAAADgAQ4AAAAAAAAAAHgAAAAAAAAAAAAAAAAAAAAAAAAA" +
        "gB94AAAAAAAAAADgAQAAAAAAAAAAAAAAAAAAAAAAAAD+AAAAAAAAAAAAgAcAAAAAAAAAeAAAAAAAAAAAAAAA+A8AAAAAAAAAAAAeAAAAAAAAAPABAAAAAAAA" +
        "AAAAAMD/AAAAAAAAAAAAeAAAAAAAAADwBwAAAAAAAAAAAAAA/AcAAAAAAAAAAOABAAAAAAAA4B8AAAAAAAAAAAAAAOB/AAAAAAAAAACABwAAAAAAAMA/AAAA" +
        "AAAAAAAAAAAA/gMAAAAAAAAAAB4AAAAAAADAfwAAAAAAAAAAAAAAAOA/AAAAAAAAAAB4AAAAAAAAgH8AAAAAAAAAAAAAAAAA/wEAAAAAAAAA4AEAAAAAAAD/" +
        "AAAAAAAAAAAAAAAAAPAfAAAAAAAAAIAHAAAAAAAA/gEAAAAAAAAAAAAAAACA/wAAAAAAAAAAHgAAAAAAAP4BAAAAAAAAAAAAAAAAAPgPAAAAAAAAAHgAAAAA" +
        "AAD8AwAAAAAAAAAAAAAAAADA/wAAAAAAAADgAQAAAAAA+AcAAAAAAAAAAAAAAAAAAPwHAAAAAAAAgAcAAAAAAPgPAAAAAAAAAAAAAAAAAADgfwAAAAAAAAAe" +
        "AAAAAADwDwAAAAAAAAAAAAAAAAAAAP4DAAAAAAAAeAAAAAAA4B8AAAAAAAAAAAAAAAAAAADgPwAAAAAAAOABAAAAAMA/AAAAAAAAAAAAAAAAAAAAAP8BAAAA" +
        "AACABwAAAADAPwAAAAAAAAAAAAAAAAAAAADwHwAAAAAAAB4AAAAAgH8AAAAAAAAAAAAAAAAAAAAAgP8BAAAAAAB4AAAAAAD/AAAAAAAAAAAAAAAAAAAAAAD4" +
        "DwAAAAAA4AEAAAAA/wEAAAAAAAAAAAAAAAAAAAAAwP8AAAAAAIAHAAAAAP4BAAAAAAAAAAAAAAAAAAAAAAD8BwAAAAAAHgAAAAD8AwAAAAAAAAAAAAAAAAAA" +
        "AAAAwH8AAAAAAHgAAAAA+AcAAAAAAAAAAAAAAAAAAAAAAAD+AwAAAADgAQAAAPgHAAAAAAAAAAAAAAAAAAAAAAAA4D8AAAAAgAcAAADwDwAAAAAAAAAAAAAA" +
        "AAAAAAAAAAD/AwAAAAAeAAAA4B8AAAAAAAAAAAAAAAAAAAAAAAAA8B8AAAAAeAAAAOA/AAAAAAAAAAAAAAAAAAAAAAAAAID/AQAAAOABAADAPwAAAAAAAAAA" +
        "AAAAAAAAAAAAAAAA+A8AAACABwAAgH8AAAAAAAAGgA8AAAAAAAAAAAAAAMD/AAAAAB4AAAD/AAAAAAAAAAB+MAAAAAAAAAAAAAAA/AcAAAB4AAAA/wEAAAAA" +
        "AAAA+MEDAAAAAAAAAAAAAMB/AAAAAAAAAP4BAAAAAAAAAOAHPwAAAAAAAAAAAAAA/gMAAAAAAAD8AwAAAAAAEADAD/wBAAAAAAAAAAAAAOA/AAAAAAAA+AcA" +
        "AAAAAAAAAD/wBwAAAAAAAAAAAAAA/wMAAAAAwP8HAAAAAAAAAOB/wB8AAAAAAAAAAAAAAPAfAAAAAAD/DwAAAIAAAACA/wF/AAAAAAAAAAAAAACA/wEAAAAA" +
        "/B8AAACAAwAAAP8H/AEAAAAAAAAAAAAAAPgPAAAAAOA/AAAAAA8AAAD+B/AHAAAAAAAAAAAAAACA/wAAAADAPwAAAAA+AAAAAADAHwAAAAAAAAAAAAAAAPwD" +
        "AAAAAH8AAAAAeAAAAAAAAH8AAAAAAAAAAAAAAADADwAAAAD8AAAAACAA/wEAAAD8AQAAAAAAAAAAAAAAAD4AAAAA8AAAAAAA4P8DAAAA+AcAAAAAAAAAAAAA" +
        "AADgAAAAAMABAAAAAMD/AwAAAPgBAAAAAAAAAAAAAAAAAAMAAAAAAwAAAAAAfwAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAQAAAAAAHwAAAAAAAAAAAAAAAAA" +
        "AAAAAAAAAAAAAAAAAAAAAABwAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAADwAAAAwAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA/gMAAAAAAAAAAAAAAAAA" +
        "AAAAAAAAAAAAAAAAAAAAgP8PAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAD+AwAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA/gAAAAAAAAAAAAAA" +
        "AAAAAAAAAAAAAAAAAAAAAAAAAB8AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAEAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA8P//////DwAA" +
        "AAAAAP8AAAAAAAAAAAAAAAAAAAAAAMD//////x8AAAAAAAD4AwAAAAAAAAAAAAAAAAAAAAAA//////9/AAAAAAAA4A8AAAAAAAAAAAAAAAAAAAAAAPz/////" +
        "/wEAAAAAAIA/AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA" +
        "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA4AcAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAPA/AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAADg/wAA" +
        "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAgP8DAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAD+DwAAAAAAAAAAAAAAAAAAAACAAAAAAAAAAAAAAAAA" +
        "+H8AAAAAAAAAAAAAAAAAAAAAAAIAAAAAAAAAAAAAAOD/AwAAAAAAAAAAAAAAAAAAAAAIAAAAAAAAAAAAAAAA/w8AAAAAAAAAAAAAAAAAAAAAMAAAAAAAAAAA" +
        "AAAAAOAHAIDnwAMAAAAAAAAAAAAAAOAAAAAAAAAAAAAAAAAAAAAgnocfAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAgHg8fgAAAAAAAAAAAAAAAAAAAAAA" +
        "AAAAAAAAAAAAAADi8WAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAmIf/AQAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAGAefAAAAAAAAAAAAAAAAAAA" +
        "AAAAAAAAAAAAAAAAAACAefABAAAAAAAAAQAAAAAAAAAAAAAAAAAAAAAAAAAAAO6BBwAAAAAA8AEAAAAAAAAAAAAAAAAAAAAAAAAAAAC4BzwAAAAAAOAHAAAA" +
        "AAAAAAAAAAAAAAAAAAAAAAAA4B7gAQAAAACAHzAAAAAAAAAAAAAAAAAAAAAAAAAAAIB7gA8AAAAAAH7AAQAQAAAAAAAAAAAAAAAAAAAAAAAA7gE8AAAAAAD4" +
        "gQcA8AMAAAAAAAAAAAAAAAAAAAAAAIAHAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAHgAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAHgAAAAA" +
        "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAADgAQAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAgAcAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAe" +
        "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAeAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAOABAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA" +
        "AACABwAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAB4AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAB4AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA" +
        "AAAAAAAA4AEAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAIAHAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAHgAAAAAAAAAAAAAAAAAAAAAAAAAA" +
        "AAAAAAAAAAAAAHgAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAADgAQAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAgAcAAAAAAAAAAAAAAAAAAAAA" +
        "AAAAAAAAAAAAAAAAAAAeAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAeAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAOABAAAAAAAAAAAAAAAA" +
        "AAAAAAAAAAAAAAAAAAAAAACABwAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAB4AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAB4AAAAAAAAAAAA" +
        "AAAAAAAAAAAAAAAAAAAAAAAAAAAA4AEAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAIAHAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAHgAAAAAA" +
        "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAHgAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAADgAQAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAgAcA" +
        "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAeAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAeAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA" +
        "AOABAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAACABwAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAB4AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA" +
        "AAAAAAB4AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA4AEAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAIAHAAAAAAAAAAAAAAAAAAAAAAAAAAAA" +
        "AAAAAAAAAAAAHgAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAHgAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAADgAQAAAAAAAAAAAAAAAAAAAAAA" +
        "AAAAAAAAAAAAAAAAgAcAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAeAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAeAAAAAAAAAAAAAAAAAAA" +
        "AAAAAAAAAAAAAAAAAAAAAOABAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAACABwAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAB4AAAAAAAAAAAAA" +
        "AAAAAAAAAAAAAAAAAAAAAAAAAAB4AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA4AEAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAIAHAAAAAAAA" +
        "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAHgAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAHgAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAADgAQAA" +
        "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAgAcAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAeAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA" +
        "eAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAOABAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAACABwAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA" +
        "AAAAAB4AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAB4AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA4AEAAAAAAAAAAAAAAAAAAAAAAAAAAAAA" +
        "AAAAAAAAAIAHAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAHgAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAHgAAAAAAAAAAAAAAAAAAAAAAAAA" +
        "AAAAAAAAAAAAAADgAQAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAgAcAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAeAAAAAAAAAAAAAAAAAAAA" +
        "AAAAAAAAAAAAAAAAAAAAeAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAOABAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAACABwAAAAAAAAAAAAAA" +
        "AAAAAAAAAAAAAAAAAAAAAAAAAB4AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAB4AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA4AEAAAAAAAAA" +
        "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAIAHAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAHgAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAHgAAAAA" +
        "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAADgAQAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAgAcAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAe" +
        "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAeAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAOABAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA" +
        "AACABwAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAB4AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAB4AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA" +
        "AAAAAAAA4AEAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAIAHAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAHgAAAAAAAAAAAAAAAAAAAAAAAAAA" +
        "AAAAAAAAAAAAAHgAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAADgAQAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAgAcAAAAAAAAAAAAAAAAAAAAA" +
        "AAAAAAAAAAAAAAAAAAAeAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAeAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAOABAAAAAAAAAAAAAAAA" +
        "AAAAAAAAAAAAAAAAAAAAAACABwAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAB4AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAB4AAAAAAAAAAAA" +
        "AAAAAAAAAAAAAAAAAAAAAAAAAAAA4AEAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAIAHAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAHgAAAAAA" +
        "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAHgAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAADgAQAAAAAAAAAAAAAAAAAAAA==");

    private static bool Zone1Protected(Vec2 p)
    {
        if ((p.X >= 178 && p.X <= 322 && p.Y >= 188 && p.Y <= 302) ||
            (p.X >= 356 && p.X <= 424 && p.Y >= 74 && p.Y <= 142)) return true;
        int x = (int)MathF.Floor(p.X / 2f), y = (int)MathF.Floor(p.Y / 2f);
        if (x < 0 || y < 0 || x >= 250 || y >= 250) return true;
        int i = y * 250 + x;
        return (Zone1Roads[i >> 3] & (1 << (i & 7))) != 0;
    }

    private bool ChaseSegmentAllowed(Monster monster, Vec2 goal)
    {
        if (!_zone.IsHeightSegmentAllowed(monster.Pos, goal)) return false;
        if (_zone.ZoneId != 1 || monster.IsSummoned || monster.Template.Id == 101 || monster.State == MonsterState.Return) return true;
        int steps = Math.Max(1, (int)MathF.Ceiling(MathF.Sqrt(Vec2.DistanceSq(monster.Pos, goal)) * 2f));
        for (int i = 1; i <= steps; i++)
        {
            float f = (float)i / steps;
            if (!InEncounter(monster, new Vec2 { X = monster.Pos.X + (goal.X - monster.Pos.X) * f,
                Y = monster.Pos.Y + (goal.Y - monster.Pos.Y) * f })) return false;
        }
        return true;
    }

    private float NeighborClearance(Vec2 p, ulong ignore)
    {
        ++AiClearanceQueries;
        // The visitor is synchronous and does not invoke another clearance query.
        _clearancePoint = p;
        _clearanceIgnore = ignore;
        _clearanceBest = 100f;
        _zone.ForEachInRadius(p, 10f, _clearanceFn);
        return _clearanceBest;
    }

    private void ClearanceVisit(ZoneEntity e)
    {
        if (e.Id != _clearanceIgnore && e.IsAlive && IsAiMonster(e))
            _clearanceBest = MathF.Min(_clearanceBest, Vec2.DistanceSq(_clearancePoint, e.Pos));
    }

    // Startup only. Prefer irregular, comfortably spaced positions rather than a
    // grid/ring or the absolute farthest point (which tends to create formations).
    private const float FieldHomeSpreadRadius = 10f;
    private const float FieldHomeMinOffset = 4f;
    private const float FieldHomeTargetClearance = 8f;
    private const int FieldHomeSpreadTries = 64;

    private bool TrySpreadFieldHome(Random rng, Vec2 center, Vec2 fallback, out Vec2 best)
    {
        best = fallback;
        if (Zone1Protected(center) || !_zone.IsWalkable(center)) return false;

        float bestClearance = !Zone1Protected(fallback) && _zone.IsWalkable(fallback)
            ? NeighborClearance(fallback, 0) : -1f;
        bool found = false;
        for (int i = 0; i < FieldHomeSpreadTries; ++i)
        {
            Vec2 p = ZoneRandom.PointInDisc(rng, center, FieldHomeSpreadRadius);
            if (Vec2.DistanceSq(center, p) < FieldHomeMinOffset * FieldHomeMinOffset
                || Zone1Protected(p) || !_zone.IsWalkable(p)) continue;
            // Do not cross a wall, a road/protected strip, or an impassable height
            // transition when relocating a spawn. Also require some body clearance.
            if (!_zone.IsHeightSegmentAllowed(center, p)
                || (_zone.BlockMap is BlockMap map && !map.IsSegmentClear(center, p))) continue;
            bool safe = true;
            int steps = Math.Max(1, (int)MathF.Ceiling(MathF.Sqrt(Vec2.DistanceSq(center, p)) * 2f));
            for (int k = 1; k <= steps; ++k)
            {
                float t = (float)k / steps;
                if (Zone1Protected(new Vec2(center.X + (p.X - center.X) * t, center.Y + (p.Y - center.Y) * t)))
                { safe = false; break; }
            }
            if (!safe) continue;
            for (int k = 0; k < 4; ++k)
            {
                float a = k * MathF.PI / 2f;
                Vec2 q = new Vec2(p.X + MathF.Cos(a) * 1.5f, p.Y + MathF.Sin(a) * 1.5f);
                if (Zone1Protected(q) || !_zone.IsWalkable(q)
                    || (_zone.BlockMap is BlockMap edgeMap && !edgeMap.IsSegmentClear(p, q))
                    || !_zone.IsHeightSegmentAllowed(p, q))
                { safe = false; break; }
            }
            if (!safe) continue;

            float clearance = NeighborClearance(p, 0);
            if (clearance >= FieldHomeTargetClearance * FieldHomeTargetClearance)
            {
                best = p;
                return true;
            }
            // Crowded or narrow terrain: only move if the alternative improves
            // clearance and is not itself packed against another live monster.
            if (clearance >= 16f && clearance > bestClearance)
            {
                best = p;
                bestClearance = clearance;
                found = true;
            }
        }
        return found;
    }

    private Vec2 PickSeparatedPoint(Vec2 center, float radius, ulong ignore, Vec2 fallback)
    {
        Vec2 best = fallback;
        float score = -1f;
        for (int i = 0; i < 96; i++)
        {
            Vec2 p = _zone.ClampToBounds(RandomPointInDisc(center, radius));
            if (Zone1Protected(p) || !_zone.IsWalkable(p)) continue;
            float d = NeighborClearance(p, ignore);
            // Prefer usable interior space rather than the edge of a road or obstacle.
            for (int k = 0; k < 4; ++k)
            {
                float angle = k * MathF.PI / 2f;
                Vec2 q = new Vec2 { X = p.X + MathF.Cos(angle) * 2f, Y = p.Y + MathF.Sin(angle) * 2f };
                if (Zone1Protected(q) || !_zone.IsWalkable(q)) d *= .65f;
            }
            if (d > score) { best = p; score = d; }
            // Evaluate all candidates: maximize nearest-neighbor distance.
        }
        return best;
    }

    private Vec2 SeparateChaseGoal(Monster monster, Vec2 goal, Vec2 target, float attackRange)
    {
        Vec2 best = goal;
        float score = InEncounter(monster, goal) && _zone.IsWalkable(goal) && ChaseSegmentAllowed(monster, goal) ? NeighborClearance(goal, monster.Id) : -1f;
        if (score >= 4f && InEncounter(monster, goal) && _zone.IsWalkable(goal)) return goal;
        for (int i = 0; i < 8; i++)
        {
            float a = i * MathF.PI / 4f + (monster.Id % 31) * (MathF.PI / 31f);
            Vec2 p = new Vec2 { X = goal.X + MathF.Cos(a) * 1.5f, Y = goal.Y + MathF.Sin(a) * 1.5f };
            if (Vec2.DistanceSq(p, target) > attackRange * attackRange || !InEncounter(monster, p) || !_zone.IsWalkable(p) || !ChaseSegmentAllowed(monster, p)) continue;
            float d = NeighborClearance(p, monster.Id);
            if (d > score) { best = p; score = d; }
        }
        return best;
    }

    // ML11K: choose an attack-ring position, not a point on the target itself.
    // Existing movement reservations protect the selected destination until arrival.
    private bool TryCombatPosition(Monster monster, Vec2 target, float engage, bool retreat, out Vec2 best)
    {
        best = monster.Pos;
        if (!(engage > .05f)) return false;
        float radius = engage * (monster.CombatStats.AttackRange >= 4f ? .85f : .92f);
        float angle = MathF.Atan2(monster.Pos.Y - target.Y, monster.Pos.X - target.X);
        float score = float.NegativeInfinity;
        BlockMap? map = _zone.BlockMap;
        for (int i = 0; i < 12; ++i)
        {
            int offset = (i + 1) / 2 * (i % 2 == 0 ? -1 : 1);
            float a = angle + offset * MathF.PI / 6f;
            Vec2 p = new Vec2 { X = target.X + MathF.Cos(a) * radius, Y = target.Y + MathF.Sin(a) * radius };
            if (!InEncounter(monster, p) || !_zone.IsWalkable(p) || !ChaseSegmentAllowed(monster, p)) continue;
            if (map != null && !map.IsSegmentClear(p, target)) continue;
            if (retreat && map != null && !map.IsSegmentClear(monster.Pos, p)) continue;
            if (Vec2.DistanceSq(p, monster._home) > monster.Template.LeashRange * monster.Template.LeashRange) continue;
            if (ReservationCrowded(monster, p)) continue;
            float clearance = NeighborClearance(p, monster.Id);
            if (clearance < DistributedMoveClearance * DistributedMoveClearance) continue;
            float value = MathF.Min(clearance, 16f) - Vec2.DistanceSq(monster.Pos, p) * .08f;
            if (value > score) { score = value; best = p; }
        }
        return !float.IsNegativeInfinity(score);
    }

    private void ThinkChase(Monster monster, ulong nowMs)
    {
        if (!InEncounter(monster, monster.Pos) ||
            (_zone.ZoneId == 1 && !monster.IsSummoned && monster.Template.Id != 101 &&
             _zone.FindEntityBase(monster._targetId) is ZoneEntity current && Zone1Protected(current.Pos)))
        {
            _zone.CancelCast(monster, SkillCancelReason.Moved);
            EnterReturn(monster);
            return;
        }

        // 시전 중에는 움직이지도 기본 공격을 하지도 않는다 (이동하면 시전이 취소된다).
        if (monster.IsCasting)
            return;

        bool rooted = _zone.IsRooted(monster);

        MonsterTemplate tmpl = monster.Template;

        if (Vec2.DistanceSq(monster.Pos, monster._home) > tmpl.LeashRange * tmpl.LeashRange)
        {
            EnterReturn(monster);
            return;
        }

        ZoneEntity? target = PickTarget(monster);
        if (target == null)
        {
            EnterReturn(monster);
            return;
        }

        // 보스는 페이즈/행동을 먼저 처리한다. 시전을 시작했으면 이번 사고는 여기까지.
        if (monster._boss != null && _boss != null && _boss.OnChase(monster, target, nowMs))
            return;

        // 몬스터 스킬은 사거리 안이고 재사용 대기가 끝났으면 기본 공격/추적보다 먼저 쓴다.
        if (tmpl.SkillId != 0 && monster._boss == null && TryUseSkill(monster, target, nowMs))
            return;

        float distSq = Vec2.DistanceSq(monster.Pos, target.Pos);
        float engage = monster.CombatStats.AttackRange * _config.EngageRatio;

        // Ranged field monsters retreat only when too close, not on every small target movement.
        // Preserve ready attacks, rooted behavior, and existing skill priority.
        if (UsesDistributedHome(monster) && !rooted && !monster.IsMoving
            && monster.CombatStats.AttackRange >= 4f && nowMs < monster.NextAttackMs
            && distSq < engage * engage * .25f
            && (!_crowdRetry.TryGetValue(monster.Id, out ulong retreatRetry) || nowMs >= retreatRetry)
            && TryCombatPosition(monster, target.Pos, engage, true, out Vec2 retreatGoal)
            && StepToward(monster, retreatGoal))
        {
            monster._lastTargetPos = target.Pos;
            return;
        }

        if (distSq <= engage * engage)
        {
            if (monster.IsMoving)
                _zone.StopMove(monster.Id);
            ReleaseMoveReservation(monster.Id);

            // 쿨다운 중에는 요청 자체를 건너뛴다.
            if (nowMs >= monster.NextAttackMs)
            {
                if (_config.BasicAttackWindup && TryBasicWindup(monster, target, nowMs))
                    return;

                switch (_zone.RequestAttack(monster, target.Id))
                {
                    case AttackResult.TargetDead:
                    case AttackResult.TargetNotFound:
                    case AttackResult.InvalidTarget:
                    case AttackResult.TargetInvulnerable:
                        monster.RemoveThreat(target.Id);        // 공격할 수 없는 대상은 어그로에서 뺀다
                        break;
                    case AttackResult.NoLineOfSight:
                        // 사거리 안이지만 벽이 가로막고 있다. 시선이 트이는 곳으로 돌아가 보고, 갈 길이 없으면 포기한다.
                        if (!StepToward(monster, target.Pos))
                            GiveUpTarget(monster, target, nowMs);
                        break;
                    default:
                        break;
                }
            }
            return;
        }

        // 속박 중에는 다가갈 수 없다. 대상을 놓친 것이 아니므로 포기하지 않고 풀릴 때까지 제자리에서 기다린다.
        if (rooted)
            return;

        float repath = _config.RepathDistance;
        if (monster.IsMoving && Vec2.DistanceSq(target.Pos, monster._lastTargetPos) <= repath * repath)
            return;

        // 대상 바로 위가 아니라 사거리 안쪽 지점을 목적지로 잡는다.
        Vec2 dest = target.Pos;
        float dist = MathF.Sqrt(distSq);
        if (dist > 1e-3f)
        {
            float stand = monster.CombatStats.AttackRange * ChaseStandRatio;
            dest.X += (monster.Pos.X - dest.X) / dist * stand;
            dest.Y += (monster.Pos.Y - dest.Y) / dist * stand;
        }

        if (UsesDistributedHome(monster))
        {
            if (_crowdRetry.TryGetValue(monster.Id, out ulong combatRetry) && nowMs < combatRetry) return;
            if (TryCombatPosition(monster, target.Pos, engage, false, out Vec2 combatGoal))
                dest = combatGoal;
            else
                dest = SeparateChaseGoal(monster, dest, target.Pos, engage);
        }
        else if (_zone.ZoneId == 1 && !monster.IsSummoned && monster.Template.Id != 101)
            dest = SeparateChaseGoal(monster, dest, target.Pos, monster.CombatStats.AttackRange);

        dest = _zone.ClampToBounds(dest);
        if (_zone.IsBlocked(dest))
            dest = target.Pos;      // 사거리 안쪽 지점이 장애물 안이면 대상 위치로 향한다

        if (StepToward(monster, dest))
            monster._lastTargetPos = target.Pos;
        else if (!monster.IsMoving)
            GiveUpTarget(monster, target, nowMs);       // 다가갈 수 없는 대상(벽에 막힘). 이동 중 거부는 다음 사고에서 다시 본다.
    }

    /// <summary>복귀 상태 사고. 스폰 지점에 도착하면 체력을 가득 채우고 대기 상태로 돌아간다.</summary>
    private void ThinkReturn(Monster monster)
    {
        if (UsesDistributedHome(monster))
        {
            ulong now = _zone.NowMs;
            float distance = MathF.Sqrt(Vec2.DistanceSq(monster.Pos, monster._home));
            if (_zone.IsRooted(monster)) _returnProgress.Remove(monster.Id);
            else if (!_returnProgress.TryGetValue(monster.Id, out var progress) || distance + .25f < progress.Best)
                _returnProgress[monster.Id] = (distance, now);
            else if (now - progress.Since >= 15000UL)
            {
                _returnProgress[monster.Id] = (distance, now);
                if (monster._nearPlayers == 0 && InEncounter(monster, monster._home)
                    && _zone.IsWalkable(monster._home)
                    && NeighborClearance(monster._home, monster.Id) >= DistributedMoveClearance * DistributedMoveClearance
                    && !ReservationCrowded(monster, monster._home))
                {
                    if (monster.IsMoving) _zone.StopMove(monster.Id);
                    ReleaseMoveReservation(monster.Id);
                    _zone.Teleport(monster.Id, monster._home);
                    ++AiReturnRecoveries;
                    return;
                }
                if (monster.IsMoving) _zone.StopMove(monster.Id);
                RemoveReservation(monster.Id);
                _crowdRetry.Remove(monster.Id);
                monster._noPathUntilMs = 0;
            }
        }
        if (monster.IsMoving)
            return;

        // 속박 중에는 복귀를 미룬다 (이동 실패를 순간이동으로 마무리하지 않는다).
        if (_zone.IsRooted(monster))
            return;

        if (Vec2.DistanceSq(monster.Pos, monster._home) < ArriveDistanceSq)
        {
            _returnProgress.Remove(monster.Id);
            _zone.Heal(monster, monster.CombatStats.MaxHp);
            monster._state = MonsterState.Idle;

            if (monster._nearPlayers == 0)
                Deactivate(monster);
            return;
        }

        // 한 걸음(경유점)씩 복귀한다. 이동 명령이 거부되면(영역 밖 설정 오류, 길이 막힘) 순간이동으로 복귀를 마무리한다.
        if (!StepToward(monster, monster._home))
        {
            // Distributed field monsters retry a blocked route instead of visibly teleporting.
            if (UsesDistributedHome(monster)) return;
            _zone.Teleport(monster.Id, monster._home);
        }
    }

    /// <summary>복귀 상태로 전환한다. 어그로를 비우고 스폰 지점으로 이동을 시작한다.</summary>
    private void EnterReturn(Monster monster)
    {
        monster._state = MonsterState.Return;
        monster.ClearAggro();

        _boss?.OnReset(monster);

        if (UsesDistributedHome(monster))
        {
            if (monster.IsMoving) _zone.StopMove(monster.Id);
            ReleaseMoveReservation(monster.Id);
            monster._noPathUntilMs = 0;
            if (!_zone.IsRooted(monster)) StepToward(monster, monster._home);
            return;
        }
        if (!StepToward(monster, monster._home) && !_zone.IsRooted(monster))
            _zone.Teleport(monster.Id, monster._home);
    }

    /// <summary>닿을 수 없는 대상을 포기한다. 어그로에서 빼고, 한동안 근접 선공으로 다시 잡지 않아 추적-복귀 반복을 막는다.</summary>
    private void GiveUpTarget(Monster monster, ZoneEntity target, ulong nowMs)
    {
        monster.RemoveThreat(target.Id);
        monster._noAggroUntilMs = nowMs + _config.PathRetryMs;
    }

    /// <summary>
    /// 몬스터를 목표 쪽으로 한 걸음 보낸다. 직선이 비어 있으면 목표로 곧장 가고, 막혀 있으면 우회 경로의 첫 경유점으로 간다.
    /// 경유점에 도착해 멈추면 다음 사고에서 다시 호출되어 다음 경유점으로 이어진다(경로를 저장하지 않는다).
    /// 경로가 없으면 PathRetryMs 동안은 탐색하지 않고 실패를 돌려준다.
    /// </summary>
    /// <returns>이동 명령을 냈으면 true</returns>
    // Check the proposed segment against current living monster positions.
    private bool SegmentCrowded(Monster monster, Vec2 goal)
    {
        _segmentStart = monster.Pos;
        _segmentEnd = goal;
        _segmentIgnore = monster.Id;
        _segmentCrowded = false;
        Vec2 mid = new Vec2 { X = (monster.Pos.X + goal.X) * .5f, Y = (monster.Pos.Y + goal.Y) * .5f };
        float radius = MathF.Sqrt(Vec2.DistanceSq(monster.Pos, goal)) * .5f + DistributedMoveClearance;
        _zone.ForEachInRadius(mid, radius, _segmentNeighborFn);
        return _segmentCrowded;
    }

    private void SegmentNeighborVisit(ZoneEntity e)
    {
        if (_segmentCrowded || e.Id == _segmentIgnore || !e.IsAlive || !IsAiMonster(e)) return;
        float dx = _segmentEnd.X - _segmentStart.X, dy = _segmentEnd.Y - _segmentStart.Y;
        float lenSq = dx * dx + dy * dy;
        if (lenSq < 1e-6f) return;
        float ox = e.Pos.X - _segmentStart.X, oy = e.Pos.Y - _segmentStart.Y;
        float dot = ox * dx + oy * dy;
        float limit = DistributedMoveClearance * DistributedMoveClearance;
        // An already overlapping monster may move away, but not deeper into its neighbor.
        if (ox * ox + oy * oy < limit && dot <= 0f) return;
        float t = Math.Clamp(dot / lenSq, 0f, 1f);
        float x = ox - dx * t, y = oy - dy * t;
        if (x * x + y * y < limit) _segmentCrowded = true;
    }

    private bool MoveWithSeparation(Monster monster, Vec2 goal)
    {
        if (!UsesDistributedHome(monster)) return _zone.MoveEntity(monster, goal);
        ulong now = _zone.NowMs;
        if (_crowdRetry.TryGetValue(monster.Id, out ulong retry) && now < retry) return true;
        if (!SegmentCrowded(monster, goal) && !ReservationCrowded(monster, goal))
            return CommitDistributedMove(monster, goal);

        float dx = goal.X - monster.Pos.X, dy = goal.Y - monster.Pos.Y;
        float length = MathF.Sqrt(dx * dx + dy * dy);
        if (length < .05f) return true;
        float step = MathF.Min(2f, length);
        float angle = MathF.Atan2(dy, dx);
        BlockMap? map = _zone.BlockMap;
        float preferred = monster.Id % 2 == 0 ? 1f : -1f;
        if (_avoidSide.TryGetValue(monster.Id, out var remembered) && now < remembered.Until)
            preferred = remembered.Side;
        for (int i = 0; i < 4; ++i)
        {
            float side = i % 2 == 0 ? preferred : -preferred;
            float a = angle + side * (i < 2 ? MathF.PI / 4f : MathF.PI / 2f);
            Vec2 p = new Vec2 { X = monster.Pos.X + MathF.Cos(a) * step, Y = monster.Pos.Y + MathF.Sin(a) * step };
            if (!_zone.IsWalkable(p) || (map != null && !map.IsSegmentClear(monster.Pos, p))
                || !_zone.IsHeightSegmentAllowed(monster.Pos, p)
                || !ChaseSegmentAllowed(monster, p) || SegmentCrowded(monster, p)
                || ReservationCrowded(monster, p)) continue;
            if (CommitDistributedMove(monster, p))
            {
                _avoidSide[monster.Id] = (side, now + 1200UL);
                return true;
            }
        }
        // Crowding is temporary, not a terrain/path failure. Retry on the next AI think.
        // Stop stale movement so a rejected path does not keep crossing the neighbor.
        if (monster.IsMoving) _zone.StopMove(monster.Id);
        RemoveReservation(monster.Id);
        _crowdRetry[monster.Id] = now + 150UL + (monster.Id % 151UL + now / 150UL % 151UL) % 151UL;
        ++AiCrowdWaits;
        return true;
    }

    private bool StepToward(Monster monster, Vec2 goal)
    {
        if (monster.State != MonsterState.Return && !InEncounter(monster, goal))
            return false;
        BlockMap? blockMap = _zone.BlockMap;
        if (blockMap == null || (blockMap.IsSegmentClear(monster.Pos, goal) && _zone.IsHeightSegmentAllowed(monster.Pos, goal)))
            return ChaseSegmentAllowed(monster, goal) && MoveWithSeparation(monster, goal);

        ulong nowMs = _zone.NowMs;
        if (nowMs < monster._noPathUntilMs)
            return UsesDistributedHome(monster); // pending retry is not a new path failure

        if (_pathBudget == 0)
            return true;        // 이번 틱 탐색 예산을 다 썼다. 제자리에서 다음 사고(주기 뒤)에 다시 시도한다
        --_pathBudget;
        ++AiPathSearchCount;

        if (!blockMap.FindPath(monster.Pos, goal, _pathScratch, _config.PathMaxNodes, _zone.WalkHeight) || _pathScratch.Count == 0)
        {
            monster._noPathUntilMs = nowMs + _config.PathRetryMs;
            return false;
        }

        if (monster.State != MonsterState.Return && !InEncounter(monster, _pathScratch[0]))
            return false;
        return ChaseSegmentAllowed(monster, _pathScratch[0]) && MoveWithSeparation(monster, _pathScratch[0]);
    }

    /// <summary>
    /// 어그로 표에서 추적할 대상을 고른다. 죽었거나 존에 없는 항목은 표에서 지운다.
    /// 위협이 가장 큰 대상을 고르되, 현재 대상보다 10%를 넘게 높을 때만 대상을 바꿔 잦은 갈아타기를 막는다.
    /// </summary>
    /// <returns>대상 엔티티, 없으면 null (이때 monster._targetId는 0)</returns>
    private ZoneEntity? PickTarget(Monster monster)
    {
        // No threat entries means no valid target, including a taunt target.
        if (monster._aggroCount == 0)
        {
            ++AiEmptyTargetCount;
            monster._targetId = 0;
            return null;
        }

        ZoneEntity? best = null;
        long bestThreat = -1;
        ZoneEntity? current = null;
        long currentThreat = 0;
        ZoneEntity? taunter = null;
        bool taunting = monster._tauntUntilMs > _zone.NowMs;

        for (int i = 0; i < monster._aggroCount;)
        {
            AggroEntry entry = monster._aggro[i];
            ZoneEntity? entity = _zone.FindEntityBase(entry.EntityId);

            if (entity == null || !entity.IsAlive || !InEncounter(monster, entity.Pos))
            {
                if (monster._targetId == entry.EntityId)
                    monster._targetId = 0;

                monster._aggro[i] = monster._aggro[--monster._aggroCount];
                continue;
            }

            if (entry.EntityId == monster._targetId)
            {
                current = entity;
                currentThreat = entry.Threat;
            }

            if (taunting && entry.EntityId == monster._tauntId)
                taunter = entity;

            if (entry.Threat > bestThreat)
            {
                best = entity;
                bestThreat = entry.Threat;
            }
            ++i;
        }

        if (best == null)
        {
            monster._targetId = 0;
            return null;
        }

        if (taunter != null)
            best = taunter;     // 도발 중에는 위협 순위와 갈아타기 억제를 무시하고 도발한 대상을 쫓는다
        else if (current != null && !ReferenceEquals(current, best) && bestThreat <= currentThreat + currentThreat / 10)
            best = current;

        monster._targetId = best.Id;
        return best;
    }

    /// <summary>선공 범위 안에서 가장 가까운 공격 가능한 플레이어를 찾는다. (생존, 무적 아님) AOI 관찰자만 훑으므로 플레이어 엔티티는 IsAoiWatcher()가 true(기본값)여야 한다.</summary>
    private ZoneEntity? FindAggroCandidate(Monster monster)
    {
        ZoneEntity? candidate = _zone.FindNearestLivePlayer(monster.Pos, monster.Template.AggroRange);
        return candidate != null && InEncounter(monster, candidate.Pos) ? candidate : null;
    }

    /// <summary>
    /// 무리 가세: source 주변의 대기 중인 몬스터가 같은 대상을 노리게 한다.
    /// source의 AssistRange 안에서, 대기 상태이고 어그로 표가 비어 있으며 보스가 아닌 살아 있는 몬스터만 깨운다.
    /// 한 번에 12마리까지만 깨워 밀집 지역에서 한 틱 비용이 튀지 않게 하며, 깨어난 몬스터는 다시 다른 몬스터를 깨우지 않는다.
    /// </summary>
    private void AlertAllies(Monster source, ulong targetId)
    {
        float range = source.Template.AssistRange;
        if (!(range > 0.0f) || source._boss != null || UsesDistributedHome(source))
            return;

        // 방문 상태를 필드로 넘겨 호출마다 클로저를 만들지 않는다. 콜백 안에서 다시 AlertAllies가 불리지 않으므로 필드로 충분하다.
        _alertSource = source;
        _alertTargetId = targetId;
        _alertNowMs = _zone.NowMs;
        _alertCount = 0;
        try
        {
            _zone.ForEachInRadius(source.Pos, range, _alertFn);
        }
        finally
        {
            _alertSource = null;
        }
    }

    private const uint MaxAlertPerCall = 12;

    private void AlertVisit(ZoneEntity e)
    {
        if (_alertCount >= MaxAlertPerCall || ReferenceEquals(e, _alertSource) || !IsAiMonster(e) || !e.IsAlive)
            return;

        Monster ally = (Monster)e;
        if (UsesDistributedHome(ally) || ally._boss != null || ally._state != MonsterState.Idle || ally.AggroCount != 0 || _alertNowMs < ally._noAggroUntilMs)
            return;

        if (_zone.ZoneId == 1 && !ally.IsSummoned &&
            (_zone.FindEntityBase(_alertTargetId) is not ZoneEntity target || !InEncounter(ally, target.Pos)))
            return;

        ally.AddThreat(_alertTargetId, 1);
        Activate(ally);
        ally._nextThinkMs = _alertNowMs;
        ++_alertCount;
    }

    /// <summary>
    /// 기본 공격을 예비 동작(시전 시간)이 있는 가상 스킬로 시작한다. 시전 중에는 멈춰 서고, 끝나는 순간 대상이 사거리 안이어야 맞는다.
    /// 일반 몬스터는 공격 간격의 30%(250~450ms) 동안 준비하고 한 명을 때린다. 보스는 700ms 준비한 뒤 앞쪽 부채꼴 안의 여럿을 때려 밀어낸다.
    /// 시전을 시작했으면 true. 거부되면 false 를 돌려주고, 호출자가 기존 즉시 기본 공격 경로로 처리(거부 사유 처리 포함)한다.
    /// </summary>
    private bool TryBasicWindup(Monster monster, ZoneEntity target, ulong nowMs)
    {
        SkillTemplate skill = BasicAttackSkill(monster);
        bool cone = skill.Shape == ESkillShape.Cone;
        if (_zone.CastSkill(monster, skill, cone ? 0UL : target.Id, target.Pos, ref monster._basicReadyAtMs) != SkillResult.Ok)
            return false;

        monster._nextAttackMs = (monster._nextAttackMs > nowMs ? monster._nextAttackMs : nowMs) + monster.CombatStats.AttackIntervalMs;
        return true;
    }

    private SkillTemplate BasicAttackSkill(Monster monster)
    {
        MonsterTemplate tmpl = monster.Template;
        bool boss = monster._boss != null;
        var key = (tmpl.Id, boss, monster.CombatStats.AttackRange, monster.CombatStats.AttackIntervalMs);
        SkillTemplate? s;
        if (_basicSkills.TryGetValue(key, out s))
            return s;

        uint interval = monster.CombatStats.AttackIntervalMs;
        s = new SkillTemplate
        {
            Id = BasicAttackSkillIdBase + tmpl.Id,
            Name = "기본 공격",
            Shape = boss ? ESkillShape.Cone : ESkillShape.Single,
            DamagePercent = 100,
            Range = monster.CombatStats.AttackRange + (boss ? 1.0f : 0.0f),
            MaxTargets = boss ? 6u : 1u,
            CooldownMs = 1,
            CastTimeMs = boss ? 700u : Math.Clamp(interval * 3u / 10u, 250u, 450u),
            Angle = boss ? 110.0f : 0.0f,
            KnockbackDistance = boss ? 1.5f : 0.0f,
        };
        _basicSkills[key] = s;
        return s;
    }

    /// <summary>몬스터 스킬을 쓴다. 재사용 대기가 끝났고 대상이 스킬 사거리 안일 때만 시전한다. Single은 대상을, Area는 대상 위치를, Self는 자기 위치를, Cone/Line은 대상 쪽 방향을 겨냥한다.</summary>
    /// <returns>시전을 시작했거나 즉시 발동했으면 true</returns>
    private bool TryUseSkill(Monster monster, ZoneEntity target, ulong nowMs)
    {
        if (_skills == null || nowMs < monster._skillReadyAtMs)
            return false;

        SkillTemplate? skill = _skills.FindSkill(monster.Template.SkillId);
        if (skill == null)
            return false;

        float distSq = Vec2.DistanceSq(monster.Pos, target.Pos);
        float reach = skill.Shape == ESkillShape.Self ? skill.Radius * 0.8f : skill.Range;
        if (distSq > reach * reach)
            return false;

        Vec2 center = target.Pos;
        ulong targetId = 0;
        if (skill.Shape == ESkillShape.Self)
            center = monster.Pos;
        else if (skill.Shape == ESkillShape.Single)
            targetId = target.Id;

        return _zone.CastSkill(monster, skill, targetId, center, ref monster._skillReadyAtMs) == SkillResult.Ok;
    }

    // ── 존 훅 전달 ───────────────────────────────────────

    /// <summary>몬스터가 피해를 입었을 때 호출한다. 플레이어가 준 피해만큼 위협을 쌓고 즉시 반응하게 한다. 복귀 중에는 어그로를 받지 않는다.</summary>
    public void OnDamaged(ZoneEntity? attacker, ZoneEntity victim, int damage)
    {
        if (attacker == null || attacker.Type != EntityType.Player || !IsAiMonster(victim))
            return;

        Monster monster = (Monster)victim;
        if (monster._state == MonsterState.Return)
            return;

        // 스킬이 위협 배율을 정했으면(ThreatBonusPercent) 피해량에 곱한다. 배율이 0 이하면 위협도 반응도 없다.
        int percent = _zone.CurrentThreatPercent;
        if (percent <= 0)
            return;
        long threat = percent == 100 ? damage : Math.Max(1L, (long)damage * percent / 100);

        bool firstBlood = monster.AggroCount == 0;
        monster.AddThreat(attacker.Id, threat);
        Activate(monster);
        monster._nextThinkMs = _zone.NowMs;

        // 처음 맞은 순간에만 주변에 알린다 (맞을 때마다 알리면 비용만 든다).
        if (firstBlood)
            AlertAllies(monster, attacker.Id);
    }

    /// <summary>
    /// 스킬이 엔티티에게 적중한 직후 호출한다. TauntMs가 있는 스킬을 플레이어가 AI 몬스터에게 쓰면 도발한다.
    /// 시전자의 위협을 표의 최고치 위로 올리고, TauntMs 동안은 위협 순위와 상관없이 시전자를 대상으로 삼게 한다.
    /// 보스(자기 행동표로 대상을 정한다)와 복귀 중인 몬스터는 도발에 면역이다.
    /// </summary>
    public void OnSkillHit(ZoneEntity caster, SkillTemplate skill, ZoneEntity victim)
    {
        if (skill.TauntMs == 0 || caster.Type != EntityType.Player || !caster.IsAlive || !IsAiMonster(victim) || !victim.IsAlive)
            return;

        Monster monster = (Monster)victim;
        if (monster._boss != null || monster._state == MonsterState.Return)
            return;

        long top = 0;
        for (int i = 0; i < monster._aggroCount; ++i)
        {
            if (monster._aggro[i].EntityId != caster.Id && monster._aggro[i].Threat > top)
                top = monster._aggro[i].Threat;
        }

        long mine = monster.GetThreat(caster.Id);

        bool firstBlood = monster.AggroCount == 0;
        if (mine <= top)
            monster.AddThreat(caster.Id, top - mine + 1);

        monster._tauntId = caster.Id;
        monster._tauntUntilMs = _zone.NowMs + skill.TauntMs;
        Activate(monster);
        monster._nextThinkMs = _zone.NowMs;

        if (firstBlood)
            AlertAllies(monster, caster.Id);
    }

    /// <summary>
    /// 플레이어가 다른 엔티티를 치유해 실제로 체력이 회복됐을 때 호출한다. 치유받은 대상이 어그로 표에 있는 몬스터마다
    /// 회복량의 HealThreatPercent만큼 치유자에게 위협을 더한다(치유자도 몬스터의 표적이 된다).
    /// </summary>
    public void OnHealedBy(ZoneEntity source, ZoneEntity target, int healed)
    {
        if (source.Type != EntityType.Player || _config.HealThreatPercent == 0 || !(_config.HealThreatRange > 0.0f) || healed <= 0)
            return;

        _healSource = source;
        _healTargetId = target.Id;
        _healThreat = Math.Max(1L, (long)healed * _config.HealThreatPercent / 100);
        try
        {
            _zone.ForEachInRadius(target.Pos, _config.HealThreatRange, _healFn);
        }
        finally
        {
            _healSource = null;
        }
    }

    private void HealVisit(ZoneEntity e)
    {
        if (!IsAiMonster(e) || !e.IsAlive)
            return;

        Monster monster = (Monster)e;
        if (monster._state == MonsterState.Return)
            return;

        if (monster.GetThreat(_healTargetId) > 0)       // 표에 있는 항목의 위협은 항상 1 이상이다
            monster.AddThreat(_healSource!.Id, _healThreat);
    }

    /// <summary>몬스터가 죽었을 때 호출한다. AI 목록에서 빼고 어그로를 비운다.</summary>
    public void OnDied(ZoneEntity victim)
    {
        if (!IsAiMonster(victim))
            return;

        Monster monster = (Monster)victim;
        monster.ClearAggro();
        monster._state = MonsterState.Idle;
        Deactivate(monster);

        _bossStatus.Died(monster.Id, _zone.NowMs, GetRespawnDelayMs(monster));
        _boss?.OnDied(monster);

        // 소환수는 부활하지 않으므로 시체를 잠시 두었다 치운다.
        if (monster._summoned)
        {
            ulong id = monster.Id;
            _zone.ScheduleAfter(BossSystem.AddCorpseMs, zone => ((FieldZoneBase)zone).RemoveEntity(id));
        }
    }

    /// <summary>몬스터가 부활했을 때 호출한다. 복귀 지점을 새 위치로 갱신하고, 시야에 플레이어가 있으면 AI를 깨운다.</summary>
    public void OnRespawned(ZoneEntity entity)
    {
        if (!IsAiMonster(entity))
            return;

        Monster monster = (Monster)entity;
        ReleaseMoveReservation(monster.Id);
        monster._home = monster.Pos;
        monster._state = MonsterState.Idle;
        monster.ClearAggro();

        _processedBossDeaths.Remove(monster.Id);
        _bossStatus.Respawned(monster.Id);
        _boss?.OnReset(monster);

        if (monster._nearPlayers > 0)
            Activate(monster);
    }

    /// <summary>몬스터가 존에서 제거되기 직전에 호출한다. AI 활성 목록에서 빼서 제거된 엔티티가 남지 않게 한다.</summary>
    public void OnRemoved(ZoneEntity entity)
    {
        if (!IsAiMonster(entity))
            return;

        Monster removed = (Monster)entity;
        Deactivate(removed);

        _persistentBossKeys.Remove(removed.Id);
        _processedBossDeaths.Remove(removed.Id);
        _bossStatus.Remove(removed.Id);
        _boss?.OnRemoved(removed);

        if (_monsterCount > 0)
            --_monsterCount;
    }

    // ── 존 정책 위임 ─────────────────────────────────────

    /// <summary>이 시스템이 발급한 AI 몬스터인지 확인한다. (엔티티 종류가 Monster이고 ID가 몬스터 대역)</summary>
    public bool IsAiMonster(ZoneEntity entity) => entity.Type == EntityType.Monster && (entity.Id & MonsterIds.Base) != 0;

    // Fixed-grade encounters only; random elite rolls retain template timing.
    private static uint FixedGradeRespawn(SpawnEntry spawn, MonsterGrade grade)
    {
        if (spawn.ZoneId != 1 || spawn.GradeChancePermille != 1000 || spawn.Grade != (uint)grade)
            return 0;
        return grade switch
        {
            MonsterGrade.Elite => 30000u,
            MonsterGrade.Rare => 300000u,
            MonsterGrade.MiniBoss => 600000u,
            MonsterGrade.Boss => 1800000u,
            _ => 0u
        };
    }

    /// <summary>AI 몬스터의 부활 지연(템플릿의 RespawnMs). AI 몬스터가 아니거나 소환수면 FieldZoneBase.NoRespawn.</summary>
    public uint GetRespawnDelayMs(ZoneEntity entity)
    {
        if (!IsAiMonster(entity))
            return FieldZoneBase.NoRespawn;

        Monster monster = (Monster)entity;
        return monster._summoned ? FieldZoneBase.NoRespawn
            : monster.SpawnRespawnMs != 0 ? monster.SpawnRespawnMs : monster.Template.RespawnMs;
    }

    /// <summary>AI 몬스터의 부활 위치를 정한다. 스폰 중심 반경 안의 무작위 지점이며 존 영역으로 보정한다.</summary>
    /// <returns>AI 몬스터면 true (아니면 pos를 건드리지 않음)</returns>
    public bool GetRespawnPos(ZoneEntity entity, ref Vec2 pos)
    {
        if (!IsAiMonster(entity))
            return false;

        Monster monster = (Monster)entity;
        if (UsesDistributedHome(monster) && !Zone1Protected(monster.Anchor) && _zone.IsWalkable(monster.Anchor))
        {
            pos = monster.Anchor;
            return true;
        }
        pos = _zone.ZoneId == 1 && monster.Template.Id != 101 && !monster.IsSummoned
            ? PickSeparatedPoint(monster.Anchor, monster.SpawnRadius, monster.Id, monster._home)
            : PickFreePoint(monster.Anchor, monster.SpawnRadius);
        return true;
    }

    /// <summary>원 안에서 균등하게 분포한 무작위 지점을 고른다. (반경 sqrt 보정)</summary>
    private Vec2 RandomPointInDisc(Vec2 center, float radius) => ZoneRandom.PointInDisc(_rng, center, radius);

    /// <summary>스폰 중심 반경 안에서 장애물 밖인 무작위 지점을 고른다. 영역 안으로 보정하며, 여러 번 시도해도 못 찾으면 중심을 쓴다.</summary>
    internal Vec2 PickFreePoint(Vec2 center, float radius)
    {
        const int MaxTries = 16;
        for (int i = 0; i < MaxTries; ++i)
        {
            Vec2 p = _zone.ClampToBounds(RandomPointInDisc(center, radius));
            if (_zone.IsWalkable(p))
                return p;
        }
        return _zone.ClampToBounds(center);
    }
}
