using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Game.ZoneCommon;

// Ephemeral notification contract. Never use Pub/Sub as authorization, mail storage,
// inventory mutation or transfer proof. The caller must authorize source identity.
public sealed record GroupEventEnvelope(int Version, Guid EventId, int GroupId, int ChannelId,
    int GatewayId, string Kind, ulong AccountId, string Text, long UnixMs)
{
    public const int MaxBytes = 4096;
    public static string Topic(int groupId) => groupId > 0
        ? FormattableString.Invariant($"mmorpg:group:{groupId}:events:v1")
        : throw new ArgumentOutOfRangeException(nameof(groupId));

    public bool IsValid(int groupId, long nowMs, Func<int,int,bool> knownOrigin)
    {
        if (Version!=1 || EventId==Guid.Empty || GroupId!=groupId || GroupId<=0 ||
            ChannelId<=0 || GatewayId<=0 || UnixMs<nowMs-60000 || UnixMs>nowMs+5000 ||
            Text==null || Encoding.UTF8.GetByteCount(Text)>2048 || !knownOrigin(ChannelId,GatewayId)) return false;
        return Kind switch
        {
            "chat" => AccountId!=0 && !string.IsNullOrWhiteSpace(Text),
            "mail-changed" => AccountId!=0 && Text.Length==0,
            _ => false
        };
    }

    public byte[] Encode()
    {
        byte[] bytes=JsonSerializer.SerializeToUtf8Bytes(this);
        if(bytes.Length>MaxBytes) throw new ArgumentException("Group event too large.");
        return bytes;
    }

    public static GroupEventEnvelope? Decode(byte[] bytes)
    {
        if(bytes==null || bytes.Length==0 || bytes.Length>MaxBytes) return null;
        try { return JsonSerializer.Deserialize<GroupEventEnvelope>(bytes); }
        catch(JsonException) { return null; }
    }
}

// Local bounded deduplication for one group subscription. No persistence guarantee.
public sealed class GroupEventDeduplicator
{
    private readonly object gate=new();
    private readonly Dictionary<Guid,long> seen=new();
    private readonly Queue<(Guid Id,long At)> order=new();
    public bool TryAccept(Guid id,long monotonicMs)
    {
        if(id==Guid.Empty) return false;
        lock(gate)
        {
            while(order.Count>0 && monotonicMs-order.Peek().At>=65000)
                seen.Remove(order.Dequeue().Id);
            if(seen.ContainsKey(id) || seen.Count>=4096) return false; // bounded; drop on overload
            seen.Add(id,monotonicMs); order.Enqueue((id,monotonicMs)); return true;
        }
    }
}
