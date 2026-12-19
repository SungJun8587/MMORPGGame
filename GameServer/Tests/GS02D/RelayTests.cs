using Core.Net;
using Game.Generated;
using Game.GatewayServer;
using Game.ZoneCommon;
using Xunit;

public sealed class RelayTests
{
    [Fact]
    public void ReplacementCannotBeRemovedByOldSession()
    {
        var router = new ZoneRouter();
        var old = new GatewayZoneSession(null!);
        var next = new GatewayZoneSession(null!);
        Assert.Equal(ZoneRegisterResult.Ok, router.Register(old, 1, ZoneKind.Field, 10, "old", 0, out var first));
        var snapshot = router.Snapshot();
        Assert.Equal(ZoneRegisterResult.Ok, router.Register(next, 1, ZoneKind.Field, 10, "next", 0, out var second));
        Assert.False(router.Unregister(1, old));
        Assert.Same(second, router.Find(1));
        Assert.Same(first, Assert.Single(snapshot));
        Assert.NotEqual(first!.Seq, second!.Seq);
        Assert.True(router.Unregister(1, next));
        Assert.Null(router.Find(1));
    }

    [Fact]
    public void ConcurrentReadersObserveCompleteNodes()
    {
        var router = new ZoneRouter();
        Parallel.Invoke(() => {
            for (int i = 0; i < 1000; i++) {
                var session = new GatewayZoneSession(null!);
                Assert.Equal(ZoneRegisterResult.Ok, router.Register(session, 1, ZoneKind.Field, 10, "zone", 0, out _));
                Assert.True(router.Unregister(1, session));
            }
        }, () => {
            for (int i = 0; i < 10000; i++) {
                var node = router.Find(1);
                if (node != null) { Assert.Equal(1u, node.ZoneId); Assert.NotEqual(0ul, node.Seq); Assert.NotNull(node.Session); }
                Assert.All(router.Snapshot(), n => Assert.Equal(1u, n.ZoneId));
            }
        });
    }

    [Theory]
    [InlineData(4)]
    [InlineData(4096)]
    public void DirectSendBufferMatchesExistingWireFormat(int length)
    {
        byte[] payload = new byte[length];
        PacketIO.WriteHeader(payload, length, 2000);
        byte[] expected = new byte[ZonePacket.MaxServerPacketBytes];
        int total = ZonePacket.BuildRelay(ZoneServerPacketType.ZoneRelayToZone, 123, payload, expected);
        Assert.True(total > 0);
        var direct = SendBufferManager.Open(ZoneRelayToZone.Size + length);
        int written = ZonePacket.BuildRelay(ZoneServerPacketType.ZoneRelayToZone, 123, payload, direct.Buffer);
        direct.Close(written);
        Assert.Equal(expected.AsSpan(0, total).ToArray(), direct.Data.ToArray());
    }
}
