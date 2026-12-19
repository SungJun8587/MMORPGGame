using System.Diagnostics;
using Game.ZoneCore;
using static Game.Server.Stress.Program;

namespace Game.Server.Stress;

internal sealed class ZoneWorkload : IDisposable
{
    private sealed class TestZone : FieldZone<ZoneEntity>
    {
        public readonly MonsterSystem Monsters;
        public Exception? UpdateError;
        public TestZone(MonsterData data) : base(new FieldZoneConfig
        {
            Zone = new ZoneConfig { ZoneId = 999, TickIntervalMs = 10, TimerResolutionMs = 0 },
            MinX = 0, MinY = 0, MaxX = 512, MaxY = 512, CellSize = 32, ViewCells = 1,
            AoiHysteresis = 0.1f, RegenIntervalMs = 0
        })
        {
            Monsters = new MonsterSystem(this, data, new MonsterSystemConfig
                { ThinkIntervalMs = 20, BasicAttackWindup = false });
            Monsters.AiDiagnosticsEnabled = true;
        }

        protected override void OnUpdate(uint dtMs)
        {
            try
            {
                base.OnUpdate(dtMs);
                Monsters.Update();
            }
            catch (Exception ex)
            {
                // The actual Zone isolates update failures. Preserve them for the stress result.
                UpdateError ??= ex;
            }
        }

        protected override void OnEntityRemoved(ZoneEntity entity) => Monsters.OnRemoved(entity);
        protected override void OnEntityDamaged(ZoneEntity? attacker, ZoneEntity victim, int damage) =>
            Monsters.OnDamaged(attacker, victim, damage);
        protected override void OnEntityDied(ZoneEntity victim, ZoneEntity? killer) => Monsters.OnDied(victim);
        protected override void OnEntityRespawned(ZoneEntity entity) => Monsters.OnRespawned(entity);
        protected override uint GetRespawnDelayMs(ZoneEntity victim) =>
            Monsters.IsAiMonster(victim) ? Monsters.GetRespawnDelayMs(victim) : NoRespawn;
    }

    private readonly TestZone _zone;
    private bool _disposed;

    public ZoneWorkload()
    {
        var data = new MonsterData();
        var stats = CombatStats.Default;
        stats.Attack = 0; // no lethal damage in the synthetic scene
        Check(data.AddMonster(new MonsterTemplate { Id = 500, Name = "stress", Level = 1,
            Stats = stats, Speed = 3, AggroRange = 0, LeashRange = 30 }), "Monster template failed.");
        Check(data.AddStat(500, new MonsterLevelStat(1, 100, 0, 0, 0,
            AttackRange: 2, AttackIntervalMs: 1000, Speed: 3)), "Monster stat failed.");
        for (uint i = 0; i <= 5; ++i)
            Check(data.AddGrade(new MonsterGradeStat(i, 1000, 1000, 1000, 1000, 1000,
                ExtendedScale: new ExtendedCombatStats(1000, 1000, 1000, 1000, 1000, 1000, 1000, 1000))),
                "Monster grade failed.");
        Check(data.Validate(out string error), error);
        _zone = new TestZone(data);
        Check(_zone.IsValid && _zone.Start(), "Synthetic zone failed to start.");
    }

    // All mutable zone state is touched only by its own tick thread.
    private async Task<T> OnZoneAsync<T>(Func<TestZone, T> action, CancellationToken ct)
    {
        var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Check(_zone.PostControl(_ =>
        {
            try { result.TrySetResult(action(_zone)); }
            catch (Exception ex) { result.TrySetException(ex); }
        }), "Zone rejected control action.");
        return await result.Task.WaitAsync(StepTimeout, ct);
    }

    private async Task WaitTicksAsync(uint delay, CancellationToken ct)
    {
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await OnZoneAsync(zone =>
        {
            Check(zone.ScheduleTimer(delay, _ => done.TrySetResult(true)) != 0, "Zone timer admission failed.");
            return true;
        }, ct);
        await done.Task.WaitAsync(StepTimeout, ct);
    }

    public async Task<WorkResult> RunAsync(int count, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        ZoneStats beforeStats = _zone.GetStats();
        var ids = new ulong[count];
        ulong thinkBefore = await OnZoneAsync(zone =>
        {
            Check(zone.EntityCount == 0 && zone.Monsters.ActiveCount == 0 && zone.Monsters.MonsterCount == 0,
                "Previous round retained entities.");
            ulong before = zone.Monsters.AiThinkCount;
            var player = new ZoneEntity(1, EntityType.Player);
            // Keep a high health reserve even if a synthetic attack hits.
            var stats = CombatStats.Default;
            stats.MaxHp = 1000000;
            player.SetCombatStats(stats);
            player.SetSpawnPos(new Vec2 { X = 20, Y = 20 });
            Check(zone.AddEntity(player) != null, "Player spawn failed.");
            for (int i = 0; i < count; ++i)
            {
                // Dense hotspot exercises AOI list growth; a small subset chases the watcher.
                var center = new Vec2 { X = 8 + i % 8, Y = 8 + i / 8 % 8 };
                Monster? monster = zone.Monsters.SpawnSummon(500, center, 0f, 1, i < 8 ? 1UL : 0UL);
                Check(monster != null, "Monster spawn failed.");
                ids[i] = monster!.Id;
                Check(monster.NearPlayers == 1, "Monster AOI enter missing.");
            }
            Check(zone.EntityCount == count + 1 && zone.Monsters.MonsterCount == count, "Zone spawn count mismatch.");
            return before;
        }, ct);

        await WaitTicksAsync(100, ct);
        await OnZoneAsync(zone =>
        {
            Check(zone.UpdateError == null, "Monster update threw: " + zone.UpdateError);
            Check(zone.Monsters.AiThinkCount > thinkBefore, "No AI work executed.");
            Check(zone.Teleport(1, new Vec2 { X = 450, Y = 450 }), "Watcher teleport failed.");
            foreach (ulong id in ids)
                Check(zone.FindEntity(id) is Monster m && m.NearPlayers == 0, "AOI leave count mismatch.");
            return true;
        }, ct);
        await WaitTicksAsync(100, ct);
        Dictionary<string, long> metrics = await OnZoneAsync(zone =>
        {
            Check(zone.UpdateError == null, "Monster update threw: " + zone.UpdateError);
            Check(zone.Teleport(1, new Vec2 { X = 20, Y = 20 }), "Watcher return failed.");
            foreach (ulong id in ids)
            {
                Check(zone.FindEntity(id) is Monster, "Monster disappeared.");
                Check(zone.RemoveEntity(id), "Monster removal failed.");
            }
            Check(zone.RemoveEntity(1), "Player removal failed.");
            var monsters = zone.Monsters;
            Check(zone.EntityCount == 0 && monsters.ActiveCount == 0 && monsters.MonsterCount == 0,
                "Entity or active monster list retained.");
            Check(monsters.AiReservationCount == 0 && monsters.AiReservationCellCount == 0,
                "Monster reservation index retained.");
            Check(monsters.AiReservationAuditMismatches == 0 && monsters.AiReservationInvariantFailures == 0,
                "Monster reservation audit failed.");
            return new Dictionary<string, long>
            {
                ["monsterCount"] = monsters.MonsterCount, ["active"] = monsters.ActiveCount,
                ["entities"] = zone.EntityCount, ["reservations"] = monsters.AiReservationCount,
                ["aiThinks"] = checked((long)(monsters.AiThinkCount - thinkBefore)),
                ["aiPeakThinkPerUpdateLifetime"] = checked((long)monsters.AiPeakThinkPerUpdate),
                ["aiReservationAuditMismatches"] = checked((long)monsters.AiReservationAuditMismatches)
            };
        }, ct);
        ZoneStats afterStats = _zone.GetStats();
        Check(afterStats.FailedJobs == beforeStats.FailedJobs, "Zone job failed.");
        metrics["ticks"] = checked((long)(afterStats.TickCount - beforeStats.TickCount));
        metrics["tickAllocatedBytes"] = checked((long)(afterStats.TickAllocatedBytes - beforeStats.TickAllocatedBytes));
        metrics["skippedTicks"] = checked((long)(afterStats.SkippedTicks - beforeStats.SkippedTicks));
        metrics["overrunTicks"] = checked((long)(afterStats.OverrunTicks - beforeStats.OverrunTicks));
        metrics["maxTickUsLifetime"] = checked((long)afterStats.MaxTickUs);
        return new("zone+aoi+monster", count, watch.Elapsed.TotalMilliseconds, metrics);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        // Bound the cleanup even if a regression wedges the real zone thread.
        if (!Task.Run(_zone.Dispose).Wait(StepTimeout))
        {
            Console.Error.WriteLine("Zone shutdown timed out in the isolated stress process.");
            Environment.Exit(124);
        }
    }
}
