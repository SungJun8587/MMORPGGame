using Core.Net;
using Game.Generated;
using Game.GatewayServer;
using Game.ZoneCommon;
using System.Buffers.Binary;
using Xunit;

public sealed class RelayBoundaryTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(100)]
    [InlineData(500)]
    public void MulticastRoundTrip(int count)
    {
        ulong[] ids = Enumerable.Range(1, count).Select(i => (ulong)i + uint.MaxValue).ToArray();
        byte[] payload = new byte[32];
        PacketIO.WriteHeader(payload, payload.Length, 2000);
        byte[] wire = new byte[ZoneRelayToClients.Size + count * 8 + payload.Length];
        Assert.Equal(wire.Length, ZonePacket.BuildMulticastRelay(ids, payload, wire));
        Assert.True(ZonePacket.TryParseMulticastRelay(wire, out int parsed, out var idBytes, out var body));
        Assert.Equal(count, parsed);
        for (int i = 0; i < count; i++)
            Assert.Equal(ids[i], BinaryPrimitives.ReadUInt64LittleEndian(idBytes.Slice(i * 8)));
        Assert.Equal(payload, body.ToArray());
        Assert.Equal(0, ZonePacket.BuildMulticastRelay(ids, payload, new byte[wire.Length - 1]));
        Assert.False(ZonePacket.TryParseMulticastRelay(wire.AsSpan(0, ZoneRelayToClients.Size + count * 8), out _, out _, out _));
    }

    [Fact]
    public void ConcurrentReservationsNeverExceedCapacity()
    {
        var router = new ZoneRouter();
        var session = new GatewayZoneSession(null!);
        Assert.Equal(ZoneRegisterResult.Ok, router.Register(session, 1, ZoneKind.Field, 64, "test", 0, out var node));
        int accepted = 0;
        Parallel.For(0, 4096, _ => { if (ZoneRouter.TryReserveSlot(node!)) Interlocked.Increment(ref accepted); });
        Assert.Equal(64, accepted);
        Assert.Equal(64, node!.Active);
        Parallel.For(0, accepted, _ => ZoneRouter.ReleaseSlot(node));
        Assert.Equal(0, node.Active);
    }

    [Fact]
    public void OldReservationReleaseDoesNotAffectReplacement()
    {
        var router = new ZoneRouter();
        Assert.Equal(ZoneRegisterResult.Ok, router.Register(new GatewayZoneSession(null!), 1, ZoneKind.Field, 2, "old", 0, out var old));
        Assert.True(ZoneRouter.TryReserveSlot(old!));
        Assert.Equal(ZoneRegisterResult.Ok, router.Register(new GatewayZoneSession(null!), 1, ZoneKind.Field, 2, "new", 0, out var next));
        Assert.True(ZoneRouter.TryReserveSlot(next!));
        ZoneRouter.ReleaseSlot(old!);
        Assert.Equal(0, old!.Active);
        Assert.Equal(1, next!.Active);
        Assert.Same(next, router.Find(1));
        ZoneRouter.ReleaseSlot(next);
    }
}
