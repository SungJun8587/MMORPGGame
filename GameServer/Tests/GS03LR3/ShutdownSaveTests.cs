using Game.ZoneCommon;
using Game.ZoneCore;
using Game.ZoneServer;
using Xunit;

namespace Game.Server.GS03LR3.Tests;

public sealed class ShutdownSaveTests
{
    private sealed class Link : IZoneLink
    {
        public readonly List<PlayerState> Saves = new();
        public void SendToGateway(ReadOnlySpan<byte> packet) { }
        public void SendToClient(ulong id, ReadOnlySpan<byte> packet) { }
        public void SendToClients(ReadOnlySpan<ulong> ids, ReadOnlySpan<byte> packet) { }
        public bool TrySendState(ulong session, in ZoneStateSave save)
        {
            Saves.Add(save.State);
            return true;
        }
        public bool TryRetryState(in ZoneStateSave save) => TrySendState(0, save);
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

    private static void Enter(BattleZone zone, ulong epoch)
    {
        zone.HandleRestore(new PlayerState { CharId = 11, HeroId = 1, Level = 1, OwnershipEpoch = epoch, SaveRevision = epoch == 0 ? 0UL : 3UL });
        zone.HandleEnter(21, 11, 1);
        Assert.Equal(1U, zone.PlayerCount);
    }

    [Fact]
    public async Task VersionedSnapshotWaitsForExactAckAndBlocksNewEntry()
    {
        var link = new Link();
        using var zone = MakeZone(link);
        Assert.True(zone.Start());
        var result = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        await OnZone(zone, () =>
        {
            Enter(zone, 7);
            link.Saves.Clear();
            zone.BeginShutdownDrain(result, false, false);
            var saved = Assert.Single(link.Saves);
            Assert.True(saved.Interim);
            Assert.Equal(0U, saved.ArrivalZone);
            Assert.Equal(7UL, saved.OwnershipEpoch);
            zone.HandleEnter(22, 12, 1);
            Assert.Equal(1U, zone.PlayerCount);
            zone.HandleSaveAck(new ZoneStateSaveAck { CharId = 11, OwnershipEpoch = 7, SaveRevision = saved.SaveRevision - 1 });
            Assert.False(result.Task.IsCompleted);
            zone.HandleSaveAck(new ZoneStateSaveAck { CharId = 11, OwnershipEpoch = 8, SaveRevision = saved.SaveRevision });
            Assert.False(result.Task.IsCompleted);
            zone.HandleSaveAck(new ZoneStateSaveAck { CharId = 11, OwnershipEpoch = 7, SaveRevision = saved.SaveRevision });
        });
        Assert.Null(await result.Task.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task ExistingFinalRequiresItsOwnAck()
    {
        var link = new Link();
        using var zone = MakeZone(link);
        Assert.True(zone.Start());
        var result = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        await OnZone(zone, () =>
        {
            Enter(zone, 7);
            zone.HandleLeave(21, 11);
            var saved = link.Saves.Last();
            Assert.False(saved.Interim);
            zone.BeginShutdownDrain(result, false, false);
            Assert.False(result.Task.IsCompleted);
            zone.HandleSaveAck(new ZoneStateSaveAck { CharId = 11, OwnershipEpoch = 7, SaveRevision = saved.SaveRevision });
        });
        Assert.Null(await result.Task.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task LegacySendIsNotDurabilityProof()
    {
        var link = new Link();
        using var zone = MakeZone(link);
        Assert.True(zone.Start());
        var result = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        await OnZone(zone, () =>
        {
            Enter(zone, 0);
            link.Saves.Clear();
            zone.BeginShutdownDrain(result, false, false);
            Assert.Single(link.Saves);
        });
        Assert.NotNull(await result.Task.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task NoAckRemainsPendingAndRetryKeepsRevision()
    {
        var link = new Link();
        using var zone = MakeZone(link);
        Assert.True(zone.Start());
        var result = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        await OnZone(zone, () =>
        {
            Enter(zone, 7);
            link.Saves.Clear();
            zone.BeginShutdownDrain(result, false, false);
        });
        await Task.Delay(2200);
        await OnZone(zone, () =>
        {
            Assert.False(result.Task.IsCompleted);
            Assert.True(link.Saves.Count >= 2);
            Assert.All(link.Saves, save => Assert.Same(link.Saves[0], save));
        });
    }

    [Fact]
    public async Task EmptyZoneCompletesWithoutSave()
    {
        var link = new Link();
        using var zone = MakeZone(link);
        Assert.True(zone.Start());
        var result = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        await OnZone(zone, () => zone.BeginShutdownDrain(result, false, false));
        Assert.Null(await result.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Empty(link.Saves);
    }
}
