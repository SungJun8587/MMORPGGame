using System;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Game.ZoneCommon;
using StackExchange.Redis;

namespace Game.GatewayServer;

// Transport primitive only; no client handler is registered by CFG18.
// A future caller must authenticate local publisher, authorize recipients, and
// re-read mail from GameDB. Pub/Sub is lossy and never grants ownership.
internal sealed class GroupEventSubscription : IAsyncDisposable
{
    private readonly ISubscriber subscriber;
    private readonly RedisChannel topic;
    private readonly int group;
    private readonly Func<int,int,bool> knownOrigin;
    private readonly GroupEventDeduplicator dedupe=new();
    private readonly Channel<GroupEventEnvelope> inbox=System.Threading.Channels.Channel.CreateBounded<GroupEventEnvelope>(
        new BoundedChannelOptions(256){FullMode=BoundedChannelFullMode.DropWrite,SingleReader=true,SingleWriter=false});
    private int disposed;

    private GroupEventSubscription(ISubscriber subscriber,int group,Func<int,int,bool> knownOrigin,Guid? diagnostic)
    {
        this.subscriber=subscriber;this.group=group;this.knownOrigin=knownOrigin;
        topic=GetTopic(group,diagnostic);
    }
    private static RedisChannel GetTopic(int group,Guid? diagnostic) =>
        RedisChannel.Literal(GroupEventEnvelope.Topic(group)+(diagnostic.HasValue?":diagnostic:"+diagnostic.Value.ToString("N"):""));

    internal static async Task<GroupEventSubscription> StartAsync(ISubscriber subscriber,int group,Func<int,int,bool> knownOrigin,Guid? diagnostic=null)
    {
        var result=new GroupEventSubscription(subscriber,group,knownOrigin,diagnostic);
        try {await subscriber.SubscribeAsync(result.topic,result.Receive).ConfigureAwait(false);return result;}
        catch {try{await result.DisposeAsync().ConfigureAwait(false);}catch{} throw;}
    }

    private void Receive(RedisChannel _,RedisValue value)
    {
        if(Volatile.Read(ref disposed)!=0) return;
        try
        {
            if(value.IsNull) return;
            var evt=GroupEventEnvelope.Decode((byte[]?)value??Array.Empty<byte>());
            if(evt!=null&&evt.IsValid(group,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),knownOrigin)&&
                dedupe.TryAccept(evt.EventId,Environment.TickCount64))
                inbox.Writer.TryWrite(evt); // bounded best effort, never block Redis callback
        }
        catch(Exception) { /* invalid notification is dropped, never a gameplay side effect */ }
    }

    internal ChannelReader<GroupEventEnvelope> Reader=>inbox.Reader;

    internal static Task<long> PublishAsync(ISubscriber sender,int group,GroupEventEnvelope evt,Func<int,int,bool> knownOrigin,Guid? diagnostic=null)
    {
        if(!evt.IsValid(group,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),knownOrigin))
            throw new ArgumentException("Invalid group event.");
        return sender.PublishAsync(GetTopic(group,diagnostic),evt.Encode());
    }

    public async ValueTask DisposeAsync()
    {
        if(Interlocked.Exchange(ref disposed,1)!=0) return;
        inbox.Writer.TryComplete();
        await subscriber.UnsubscribeAsync(topic,Receive).ConfigureAwait(false);
    }
}
