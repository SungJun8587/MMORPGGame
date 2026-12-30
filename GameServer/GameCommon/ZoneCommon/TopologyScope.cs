// Stable group/channel routing identity. Never a proof of ownership or safe recovery.
using System;
using System.Globalization;
using System.IO;

namespace Game.ZoneCommon;

public sealed class TopologyScope
{
    public int GroupId { get; }
    public int ChannelId { get; }
    public int GatewayId { get; }
    public TopologyScope(int groupId, int channelId, int gatewayId)
    {
        if (groupId <= 0 || channelId <= 0 || gatewayId <= 0) throw new ArgumentOutOfRangeException(nameof(groupId));
        GroupId = groupId; ChannelId = channelId; GatewayId = gatewayId;
    }
    public string GroupPrefix => FormattableString.Invariant($"mmorpg:group:{GroupId}");
    public string ChannelPrefix => FormattableString.Invariant($"{GroupPrefix}:channel:{ChannelId}");
    public string GatewayLeaseKey => FormattableString.Invariant($"{ChannelPrefix}:gateway:{GatewayId}:lease");
    public string GroupAccountKey(ulong accountId)
    {
        if (accountId == 0) throw new ArgumentOutOfRangeException(nameof(accountId));
        return FormattableString.Invariant($"{GroupPrefix}:account:{accountId}:session");
    }
    public string TicketScope => FormattableString.Invariant($"cfg08-g{GroupId}-c{ChannelId}");
    public string RelativeRecoveryRoot => Path.Combine("Group-" + GroupId.ToString("D2", CultureInfo.InvariantCulture), "Channel-" + ChannelId.ToString("D2", CultureInfo.InvariantCulture));
    public string ChannelRecoveryRoot(string root) => Path.Combine(Path.GetFullPath(root), RelativeRecoveryRoot);
    public string GatewayRecoveryDirectory(string root) => Path.Combine(ChannelRecoveryRoot(root), "Gateway-" + GatewayId.ToString(CultureInfo.InvariantCulture));
    public string ZoneRecoveryDirectory(string root, uint zoneId)
    {
        if (zoneId == 0) throw new ArgumentOutOfRangeException(nameof(zoneId));
        return Path.Combine(ChannelRecoveryRoot(root), "Zone-" + zoneId.ToString(CultureInfo.InvariantCulture));
    }
}
