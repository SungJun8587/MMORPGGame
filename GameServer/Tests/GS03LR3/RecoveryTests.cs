using Game.ZoneCommon;
using Game.ZoneCore;
using Game.ZoneServer;
using Xunit;

namespace Game.Server.GS03LR3.Tests;

public sealed class RecoveryTests
{
    private static PlayerState State(ulong id = 11, ulong epoch = 7, ulong revision = 4) =>
        new() { CharId = id, HeroId = 1, Level = 1, OwnershipEpoch = epoch, SaveRevision = revision };

    [Fact]
    public void VersionedFinalRoutesRequireExactSourceAndVersion()
    {
        var routes = new RecoveryRouteTable<object>();
        var oldLink = new object();
        var replacement = new object();
        var state = State();
        Assert.True(routes.Track(oldLink, state));
        Assert.Same(oldLink, routes.Find(state));
        Assert.False(routes.Track(replacement, state));
        Assert.Null(routes.Find(State(revision: 5)));
        Assert.False(routes.Complete(replacement, new ZoneStateSaveAck { CharId = 11, OwnershipEpoch = 7, SaveRevision = 4 }));
        Assert.False(routes.Complete(oldLink, new ZoneStateSaveAck { CharId = 11, OwnershipEpoch = 8, SaveRevision = 4 }));
        Assert.True(routes.Complete(oldLink, new ZoneStateSaveAck { CharId = 11, OwnershipEpoch = 7, SaveRevision = 4 }));
        Assert.Null(routes.Find(state));
    }

    [Fact]
    public void DisconnectedRouteIsForgottenWithoutBindingReplacement()
    {
        var routes = new RecoveryRouteTable<object>();
        var oldLink = new object();
        var other = new object();
        Assert.True(routes.Track(oldLink, State()));
        Assert.True(routes.Track(other, State(id: 12)));
        routes.ForgetSource(oldLink);
        Assert.Null(routes.Find(State()));
        Assert.Same(other, routes.Find(State(id: 12)));
    }

    [Fact]
    public void InterimAndUnversionedSavesCannotEnterFinalRetryRoutes()
    {
        var routes = new RecoveryRouteTable<object>();
        var link = new object();
        var interim = State();
        interim.Interim = true;
        Assert.False(routes.Track(link, interim));
        Assert.False(routes.Track(link, State(epoch: 0, revision: 0)));
        Assert.Null(routes.Find(interim));
    }

    [Fact]
    public void RestoreVersionRejectsDowngradeAndEqualVersionConflict()
    {
        var existing = State();
        Assert.Equal(RestoreVersionDecision.IgnoreOlder, RestoreVersionPolicy.Compare(State(revision: 3), existing));
        Assert.Equal(RestoreVersionDecision.IgnoreOlder, RestoreVersionPolicy.Compare(State(epoch: 0, revision: 0), existing));
        Assert.Equal(RestoreVersionDecision.Accept, RestoreVersionPolicy.Compare(State(revision: 5), existing));
        Assert.Equal(RestoreVersionDecision.Accept, RestoreVersionPolicy.Compare(State(), existing));
        var conflict = State();
        conflict.Exp = 7;
        Assert.Equal(RestoreVersionDecision.Conflict, RestoreVersionPolicy.Compare(conflict, existing));
    }

    private sealed class Link : IZoneLink
    {
        public bool AllowSend = true;
        public int Retries;
        public void SendToGateway(ReadOnlySpan<byte> packet) { }
        public void SendToClient(ulong id, ReadOnlySpan<byte> packet) { }
        public void SendToClients(ReadOnlySpan<ulong> ids, ReadOnlySpan<byte> packet) { }
        public bool TrySendState(ulong session, in ZoneStateSave save) => AllowSend;
        public bool TryRetryState(in ZoneStateSave save) { Retries++; return true; }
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

    [Theory]
    [InlineData(0UL, 0UL)]
    [InlineData(7UL, 4UL)]
    public async Task ResetQuarantinesOnlyAffectedPlayerAndNeverReplays(ulong epoch, ulong revision)
    {
        var link = new Link();
        using var zone = MakeZone(link);
        Assert.True(zone.Start());
        await OnZone(zone, () =>
        {
            zone.HandleRestore(State(epoch: epoch, revision: revision));
            zone.HandleEnter(21, 11, 1);
            zone.HandleEnter(22, 12, 1);
            Assert.Equal(2U, zone.PlayerCount);
            Assert.Equal(1U, zone.HandleGatewaySessionReset(new ulong[] { 21 }));
            Assert.Equal(1U, zone.PlayerCount);
            Assert.True(zone.HasRecoveryHold(11));
            Assert.False(zone.HasRecoveryHold(12));
            zone.FlushOrphanStates();
            Assert.Equal(0, link.Retries);
            zone.PublishRecoveryHealth(Environment.TickCount64 + BattleZone.RecoveryWarningAgeMs + 1);
            Assert.Equal(1, zone.RecoveryHealth.AgedOrphans);
            Assert.True(zone.HasRecoveryHold(11)); // warning age never deletes the payload
            zone.HandleRestore(State(epoch: 8, revision: 5));
            zone.HandleEnter(23, 11, 1);
            Assert.Equal(1U, zone.PlayerCount);
            Assert.True(zone.HasRecoveryHold(11));
        });
    }

    [Fact]
    public async Task FailedLegacyLeaveIsQuarantinedAndNoBlindRetry()
    {
        var link = new Link();
        using var zone = MakeZone(link);
        Assert.True(zone.Start());
        await OnZone(zone, () =>
        {
            zone.HandleEnter(21, 11, 1);
            Assert.Equal(1U, zone.PlayerCount);
            link.AllowSend = false;
            zone.HandleLeave(21, 11);
            Assert.Equal(0U, zone.PlayerCount);
            Assert.True(zone.HasRecoveryHold(11));
            link.AllowSend = true;
            zone.FlushOrphanStates();
            Assert.Equal(0, link.Retries);
            zone.HandleEnter(22, 11, 1);
            Assert.Equal(0U, zone.PlayerCount);
        });
    }

    [Fact]
    public async Task RejectedEntryDoesNotLeaveRestoreForNextAttempt()
    {
        var link = new Link();
        using var zone = MakeZone(link);
        Assert.True(zone.Start());
        await OnZone(zone, () =>
        {
            zone.HandleEnter(21, 11, 1);
            zone.HandleRestore(State());
            zone.HandleEnter(22, 11, 1); // duplicate, not allowed
            Assert.Equal(1U, zone.PlayerCount);
            zone.HandleLeave(21, 11); // legacy successful transport
            zone.HandleEnter(23, 11, 1);
            var p = Assert.IsType<ZonePlayer>(zone.FindEntity(11));
            Assert.Equal(0UL, p.OwnershipEpoch);
        });
    }
}
