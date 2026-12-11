using Game.ZoneCommon;
using Game.ZoneCore;

namespace Game.ZoneServer;

public sealed partial class BattleZone
{
    private ulong _sentBossRevision;
    private void SendBossSnapshot(ZonePlayer player)
        => SendBossSnapshot(player, _monsters.GetBossStatuses());

    private void SendBossSnapshot(ZonePlayer player, BossStatus[] statuses)
    {
        SendPacket(player, new ZcBossStatusNotify { ZoneId = ZoneId });
        foreach (var boss in statuses)
            SendPacket(player, new ZcBossStatusNotify {
                ZoneId = ZoneId, EntityId = boss.EntityId, MonsterId = boss.MonsterId,
                Level = boss.Level, Grade = (byte)boss.Grade, X = boss.X, Y = boss.Y,
                Flags = (byte)(boss.Alive ? 1 : boss.RemainingMs.HasValue ? 2 : 3),
                RemainingMs = boss.RemainingMs ?? 0
            });
    }

    private void UpdateBossSnapshots()
    {
        ulong revision = _monsters.BossStatusRevision;
        if (revision == _sentBossRevision) return;
        if (_sessionToPlayer.Count != 0)
        {
            var statuses = _monsters.GetBossStatuses();
            foreach (var player in _sessionToPlayer.Values)
                if (!player.IsLeaving) SendBossSnapshot(player, statuses);
        }
        _sentBossRevision = revision;
    }
}
