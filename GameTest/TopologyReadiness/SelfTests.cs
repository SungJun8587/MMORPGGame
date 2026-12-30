using Game.ZoneCommon;
internal static class SelfTests
{
    internal static void Run(Report r)
    {
        void Check(string name,bool result)=>r.Add("CFG18","self-test",name,result);
        bool Known(int c,int g)=>c==1&&g==101;
        long now=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var evt=new GroupEventEnvelope(1,Guid.NewGuid(),1,1,101,"chat",123,"hello",now);
        Check("valid event",evt.IsValid(1,now,Known));
        Check("round trip",GroupEventEnvelope.Decode(evt.Encode())==evt);
        Check("wrong group",!evt.IsValid(2,now,Known));
        Check("wrong origin",!(evt with {GatewayId=102}).IsValid(1,now,Known));
        Check("stale event",!(evt with {UnixMs=now-60001}).IsValid(1,now,Known));
        Check("future event",!(evt with {UnixMs=now+5001}).IsValid(1,now,Known));
        Check("bad kind",!(evt with {Kind="transfer"}).IsValid(1,now,Known));
        Check("mail contains payload",!(evt with {Kind="mail-changed"}).IsValid(1,now,Known));
        Check("mail notification", (evt with {Kind="mail-changed",Text=""}).IsValid(1,now,Known));
        Check("oversized UTF-8",!(evt with {Text=new string('한',700)}).IsValid(1,now,Known));
        Check("malformed json",GroupEventEnvelope.Decode(new byte[]{1,2,3})==null);
        Check("oversized input",GroupEventEnvelope.Decode(new byte[4097])==null);
        Check("topic isolation",GroupEventEnvelope.Topic(1)!=GroupEventEnvelope.Topic(2));
        var seen=new GroupEventDeduplicator();
        Check("first event accepted",seen.TryAccept(evt.EventId,100));
        Check("duplicate rejected",!seen.TryAccept(evt.EventId,101));
        Check("expired duplicate slot recycled",seen.TryAccept(evt.EventId,65100));
        var cap=new GroupEventDeduplicator(); bool filled=true;
        for(int i=0;i<4096;i++) filled&=cap.TryAccept(Guid.NewGuid(),100);
        Check("bounded dedup",filled&&!cap.TryAccept(Guid.NewGuid(),100));
        // The path checks do not create any journal or touch a game directory.
        string root=Path.Combine(Path.GetTempPath(),"cfg18-"+Guid.NewGuid().ToString("N"));
        string legacy=Path.Combine(root,"legacy");
        string scoped=Path.Combine(root,"scoped");
        ScopedRecoveryPaths.VerifyDistinct(legacy,scoped);
        Check("distinct roots",true);
        bool rejected=false;
        try {ScopedRecoveryPaths.VerifyDistinct(legacy,Path.Combine(legacy,"Group-01"));}catch(InvalidOperationException){rejected=true;}
        Check("overlapping child rejected",rejected);
        rejected=false;
        try {ScopedRecoveryPaths.VerifyDistinct(legacy,legacy);}catch(InvalidOperationException){rejected=true;}
        Check("same root rejected",rejected);
        var a=new TopologyScope(1,1,101);var b=new TopologyScope(1,2,102);
        Check("zone paths differ",a.ZoneRecoveryDirectory(scoped,1)!=b.ZoneRecoveryDirectory(scoped,1));
        Check("group account shared",a.GroupAccountKey(42)==b.GroupAccountKey(42));
    }
}
