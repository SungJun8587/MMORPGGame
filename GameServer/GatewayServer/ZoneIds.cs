// Zone 0 is reserved for the unassigned state; the old test-zone alias is retired.
namespace Game.GatewayServer;

internal static class ZoneIds
{
    public static uint ToInternal(uint wire) => wire == 0x7FFF0000u ? 0u : wire;
    public static uint ToWire(uint internalId) => internalId == 0x7FFF0000u ? 0u : internalId;
}
