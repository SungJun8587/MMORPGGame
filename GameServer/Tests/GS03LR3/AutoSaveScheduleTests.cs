using Game.ZoneCommon;
using Game.ZoneCore;
using Game.ZoneServer;
using Xunit;

namespace Game.Server.GS03LR3.Tests;

public sealed class AutoSaveScheduleTests
{
    [Fact]
    public void DirtyAgeAndInitialDeadlineDoNotResetOnNewMutation()
    {
        var s = new AutoSaveSchedule();
        s.MarkDirty(1000, 29);
        Assert.Equal(31000L, s.DueMs);
        s.MarkDirty(20000, 29);
        Assert.Equal(1000L, s.DirtySinceMs);
        Assert.False(s.CanAttempt(30999, false));
        Assert.True(s.CanAttempt(31000, false));
    }

    [Fact]
    public void TransportFailuresHaveBoundedBackoffAndBlockImmediateFlood()
    {
        var s = new AutoSaveSchedule();
        s.MarkDirty(1000, 1);
        long now = 1000;
        foreach (long delay in new long[] { 2000, 4000, 8000, 16000, 30000, 30000 })
        {
            Assert.True(s.CanAttempt(now, true));
            s.RecordSendFailure(now);
            Assert.Equal(now + delay, s.DueMs);
            Assert.False(s.CanAttempt(s.DueMs - 1, true));
            now = s.DueMs;
        }
        Assert.True(s.Dirty);
        Assert.Equal(1000L, s.DirtySinceMs);
    }

    [Fact]
    public void AckTimeoutDoesNotClearDirtyAndExtendsNextWait()
    {
        var s = new AutoSaveSchedule();
        s.MarkDirty(1000, 1);
        s.RecordVersionedSend(1000, 7);
        Assert.False(s.IsAckTimedOut(10999));
        Assert.True(s.IsAckTimedOut(11000));
        s.NoteAckTimeout();
        Assert.True(s.Dirty);
        s.RecordVersionedSend(11000, 8);
        Assert.Equal(31000L, s.DueMs);
        Assert.False(s.TryAcknowledge(12000, 7, true, out _));
        Assert.True(s.TryAcknowledge(15000, 8, true, out long latency));
        Assert.Equal(4000L, latency);
        Assert.False(s.Dirty);
    }

    [Fact]
    public void EarlierMutationReceiptKeepsNewerMutationDirtyAndDue()
    {
        var s = new AutoSaveSchedule();
        s.MarkDirty(1000, 1);
        s.RecordVersionedSend(1100, 7);
        s.MarkDirty(1101, 1);
        Assert.True(s.TryAcknowledge(1200, 7, false, out long latency));
        Assert.Equal(100L, latency);
        Assert.True(s.Dirty);
        Assert.False(s.WaitingAck);
        Assert.Equal(1000L, s.DirtySinceMs);
        Assert.True(s.CanAttempt(1200, false));
        Assert.False(s.TryAcknowledge(1201, 7, true, out _));
    }

    private sealed class Link : IZoneLink
    {
        public readonly List<PlayerState> Saves = new();
        public bool AllowSend = true;
        public bool SupportsVersionedInterimSave { get; set; } = true;
        public void SendToGateway(ReadOnlySpan<byte> packet) { }
        public void SendToClient(ulong id, ReadOnlySpan<byte> packet) { }
        public void SendToClients(ReadOnlySpan<ulong> ids, ReadOnlySpan<byte> packet) { }
        public bool TrySendState(ulong session, in ZoneStateSave save)
        {
            Saves.Add(save.State);
            return AllowSend;
        }
    }

    private static BattleZone MakeZone(Link link) => new(
        new FieldZoneConfig { Zone = new ZoneConfig { ZoneId = 99, TickIntervalMs = 10, TimerResolutionMs = 0 } },
        link, new Vec2(100, 100), null, null, new MonsterSystemConfig());

    private static async Task OnZone(BattleZone zone, Action job)
    {
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.True(zone.PostControl(_ =>
        {
            try { job(); done.TrySetResult(true); }
            catch (Exception ex) { done.TrySetException(ex); }
        }));
        await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private static ZonePlayer Enter(BattleZone zone, ulong epoch)
    {
        zone.HandleRestore(new PlayerState { CharId = 11, HeroId = 1, Level = 1,
            OwnershipEpoch = epoch, SaveRevision = epoch == 0 ? 0UL : 3UL });
        zone.HandleEnter(21, 11, 1);
        return Assert.IsType<ZonePlayer>(zone.FindEntity(11));
    }

    [Fact]
    public async Task ActualZoneRetriesWithoutCreatingMutationAndOnlyCurrentAckCleans()
    {
        var link = new Link();
        using var zone = MakeZone(link);
        Assert.True(zone.Start());
        await OnZone(zone, () =>
        {
            ZonePlayer p = Enter(zone, 7);
            link.Saves.Clear();
            p.SaveDirty = true;
            ulong mutation = p.MutationRevision;
            long now = Environment.TickCount64;
            link.AllowSend = false;
            Assert.True(zone.TryScheduledSave(p, now, true));
            Assert.True(p.SaveDirty);
            Assert.False(zone.TryScheduledSave(p, now + 1, true));
            link.AllowSend = true;
            Assert.True(zone.TryScheduledSave(p, p.SaveSchedule.DueMs, false));
            Assert.Equal(mutation, p.MutationRevision);
            Assert.Equal(2, link.Saves.Count);
            Assert.True(link.Saves[1].SaveRevision > link.Saves[0].SaveRevision);
            var sent = link.Saves[1];

            p.SaveDirty = true;
            zone.HandleSaveAck(new ZoneStateSaveAck { CharId = 11, OwnershipEpoch = 7, SaveRevision = sent.SaveRevision });
            Assert.True(p.SaveDirty);
            Assert.False(p.SaveSchedule.WaitingAck);
            Assert.True(zone.TryScheduledSave(p, p.SaveSchedule.DueMs, false));
            var newest = link.Saves.Last();
            zone.HandleSaveAck(new ZoneStateSaveAck { CharId = 11, OwnershipEpoch = 7, SaveRevision = sent.SaveRevision });
            Assert.True(p.SaveDirty);
            zone.HandleSaveAck(new ZoneStateSaveAck { CharId = 11, OwnershipEpoch = 8, SaveRevision = newest.SaveRevision });
            Assert.True(p.SaveDirty);
            zone.HandleSaveAck(new ZoneStateSaveAck { CharId = 11, OwnershipEpoch = 7, SaveRevision = newest.SaveRevision });
            Assert.False(p.SaveDirty);
        });
    }

    [Fact]
    public async Task UnsupportedVersionedInterimDoesNotSendOrConsumeRevision()
    {
        var link = new Link { SupportsVersionedInterimSave = false };
        using var zone = MakeZone(link);
        Assert.True(zone.Start());
        await OnZone(zone, () =>
        {
            var p = Enter(zone, 7);
            link.Saves.Clear();
            p.SaveDirty = true;
            ulong revision = p.SaveRevision;
            Assert.True(zone.TryScheduledSave(p, Environment.TickCount64, true));
            Assert.Empty(link.Saves);
            Assert.Equal(revision, p.SaveRevision);
            Assert.True(p.SaveDirty);
            Assert.False(p.SaveSchedule.WaitingAck);
        });
    }

    [Fact]
    public async Task LegacyTransportAcceptanceDoesNotCreatePendingDurableAck()
    {
        var link = new Link();
        using var zone = MakeZone(link);
        Assert.True(zone.Start());
        await OnZone(zone, () =>
        {
            var p = Enter(zone, 0);
            link.Saves.Clear();
            p.SaveDirty = true;
            Assert.True(zone.TryScheduledSave(p, Environment.TickCount64, true));
            Assert.Single(link.Saves);
            Assert.False(p.SaveDirty);
            Assert.False(p.SaveSchedule.WaitingAck);
        });
    }
}
