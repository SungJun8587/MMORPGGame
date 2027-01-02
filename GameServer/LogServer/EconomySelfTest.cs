using System.Text;
using System.Text.Json;
using Core.EventLog;

namespace Game.LogServer;

internal static class EconomySelfTest
{
    private sealed class CaptureStore : ILogStore
    {
        public readonly Dictionary<Guid, LogRow> Rows = new();
        private readonly Dictionary<string, (FileIdentity File, Checkpoint Point)> points = new();
        public Task VerifyScopeAsync(CancellationToken ct) => Task.CompletedTask;
        public Task<Checkpoint> ReadAsync(FileIdentity file,CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (!points.TryGetValue(Convert.ToHexString(file.Id),out var p)) return Task.FromResult(new Checkpoint(0,0,false));
            if (!p.File.Hash.SequenceEqual(file.Hash) || p.File.Length != file.Length) throw new InvalidDataException("Hash conflict.");
            return Task.FromResult(p.Point);
        }
        public async Task<bool> CommitAsync(FileIdentity file,Checkpoint expected,IReadOnlyList<LogRow> rows,CancellationToken ct)
        {
            if (await ReadAsync(file,ct) != expected) return false;
            var staged = new Dictionary<Guid,LogRow>(Rows);
            foreach(var row in rows)
            {
                var id = row.Envelope.Event.EventId;
                if (staged.TryGetValue(id,out var before) && !before.Hash.SequenceEqual(row.Hash)) throw new InvalidDataException("Event conflict.");
                staged[id] = row;
            }
            foreach (var row in staged) Rows[row.Key] = row.Value;
            long offset=rows[^1].EndOffset;
            points[Convert.ToHexString(file.Id)]=(file,new Checkpoint(offset,expected.Count+rows.Count,offset==file.Length));
            return true;
        }
    }

    private static void Check(bool success,string name)
    {
        if (!success) throw new InvalidOperationException(name);
        Console.WriteLine("PASS economy: "+name);
    }

    private static void Reject(Action action,string name)
    {
        bool rejected=false;
        try { action(); }
        catch (Exception ex) when (ex is ArgumentException or InvalidDataException or JsonException or OverflowException) { rejected=true; }
        Check(rejected,name);
    }

    public static async Task RunAsync(string root)
    {
        root=Path.Combine(root,"economy");
        Directory.CreateDirectory(root);
        var src=EventSource.Create(EventServerRole.ZoneServer,1,1,1,1,Guid.NewGuid());
        var tx=Guid.NewGuid();
        var now=DateTimeOffset.UtcNow;
        var snapshot=new EquipmentSnapshot(3,1,100,true,false,false,[],[]);
        EconomyChange[] changes=[
            new CurrencyMovement(tx,1,CurrencyType.Gold,AssetOperation.Gain,AssetFlowType.Create,CurrencyReason.MonsterDrop,5,10,15),
            new CurrencyMovement(tx,1,CurrencyType.RedDiamond,AssetOperation.Consume,AssetFlowType.Destroy,CurrencyReason.ShopPurchase,-1,10,9),
            new CurrencyMovement(tx,1,CurrencyType.BlueDiamond,AssetOperation.Gain,AssetFlowType.Create,CurrencyReason.Payment,2,10,12),
            new EquipmentMovement(tx,2,123,5,AssetOperation.Gain,AssetFlowType.Create,EquipmentReason.MonsterDrop,snapshot),
            new EquipmentEnhancement(tx,3,123,5,3,4,EquipmentEnhanceOutcome.Success,EnhanceFailureAction.None),
            new EquipmentUpgrade(tx,4,123,5,6,1,2,EquipmentUpgradeOperation.Upgrade),
            new EquipmentOptionChange(tx,5,123,6,EquipmentOptionOperation.Add,[],[new(1,10,false)]),
            new EquipmentSocketChange(tx,6,123,6,EquipmentSocketOperation.Insert,[new(0,0)],[new(0,10)]),
            new EquipmentStateChange(tx,7,123,6,EquipmentStateOperation.Lock,false,true),
            new ItemMovement(tx,8,100,AssetOperation.Consume,AssetFlowType.Destroy,ItemReason.EnhanceMaterial,-5,10,5)
        ];
        string[] prefixes=["GOLD","RED_DIAMOND","BLUE_DIAMOND","EQUIPMENT","EQUIPMENT_ENHANCE","EQUIPMENT_UPGRADE","EQUIPMENT_OPTION","EQUIPMENT_SOCKET","EQUIPMENT_STATE","ITEM"];
        string[] tables=["gold_logs","red_diamond_logs","blue_diamond_logs","equipment_logs","equipment_enhance_logs","equipment_upgrade_logs","equipment_option_logs","equipment_socket_logs","equipment_state_logs","item_logs"];
        ServiceEvent Make(EconomyChange c) => new(Guid.NewGuid(),now,EconomyValidation.KindOf(c),EventResult.Success,1,1,Economy:c);
        for (int i=0;i<changes.Length;i++)
        {
            var e=Make(changes[i]);
            EventLogFormat.ValidateEnvelope(new(2,src,e));
            Check(EventLogFormat.Prefix(e.Category)==prefixes[i] && EconomySql.Project(changes[i]).Table==tables[i],"route "+prefixes[i]);
        }
        Check((int)CurrencyType.Gold==1 && (int)CurrencyType.BlueDiamond==2 && (int)CurrencyType.RedDiamond==3,"authoritative currency IDs");
        Check((int)EventCategory.Account==0 && (int)EventKind.ZoneExited==9 && (int)CurrencyReason.QuestReward==0,"legacy enum ordinals");
        // Golden v1 wire layout: new nullable property and role projection must not alter bytes.
        const string legacy = """{"EventVersion":1,"Source":{"ServerRole":"AccountServer","GroupId":0,"ChannelId":0,"ZoneId":0,"InstanceId":1,"RunId":"11111111-1111-1111-1111-111111111111"},"Event":{"EventId":"22222222-2222-2222-2222-222222222222","TimestampUtc":"2027-01-01T00:00:00+00:00","Kind":"RegistrationSucceeded","Result":"Success","AccountId":1,"CharacterId":null,"SessionId":null,"CorrelationId":null,"Currency":null,"TransportSessionId":null,"AuthMethod":null}}""";
        var old=JsonSerializer.Deserialize<EventEnvelope>(legacy,EventLogFormat.Json)!;
        EventLogFormat.ValidateEnvelope(old);
        Check(JsonSerializer.Serialize(old,EventLogFormat.Json)==legacy,"v1 golden serialization and dedupe hash");
        var good=Make(changes[0]);
        Reject(()=>EventLogFormat.ValidateEnvelope(new(1,src,good)),"reject v2 in v1");
        Reject(()=>EventLogFormat.ValidateEnvelope(new(2,old.Source,good)),"reject global economy");
        Reject(()=>Make(((CurrencyMovement)changes[0]) with {BalanceAfter=16}).Validate(),"reject incorrect arithmetic");
        Reject(()=>Make(((CurrencyMovement)changes[0]) with {CurrencyType=(CurrencyType)99}).Validate(),"reject unknown currency");
        Reject(()=>Make(((CurrencyMovement)changes[0]) with {Operation=AssetOperation.Consume}).Validate(),"reject incorrect direction");
        Reject(()=>Make(((CurrencyMovement)changes[0]) with {Flow=AssetFlowType.TransferOut}).Validate(),"reject incorrect flow");
        Reject(()=>(good with {Kind=EventKind.ItemMovement}).Validate(),"reject kind mismatch");
        Reject(()=>Make(((EquipmentEnhancement)changes[4]) with {FailureAction=EnhanceFailureAction.Destroy}).Validate(),"reject success with destruction");
        Reject(()=>Make(((EquipmentStateChange)changes[8]) with {AfterFlag=false}).Validate(),"reject meaningless state");
        var failed=Make(((EquipmentEnhancement)changes[4]) with {Outcome=EquipmentEnhanceOutcome.Failure,FailureAction=EnhanceFailureAction.Keep,EnhanceAfter=3}) with {Result=EventResult.Rejected};
        failed.Validate();
        var producer=new EventLogOptions {Directory=root, BatchSize=1, RotationIntervalMs=60000};
        string run;
        await using(var writer=new EventFileWriter(producer,src))
        {
            run=writer.RunDirectory;
            foreach(var c in changes) await writer.WriteAsync(Make(c));
            await writer.WriteAsync(failed);
            // Legacy currency remains a different category and version.
            await writer.WriteAsync(new ServiceEvent(Guid.NewGuid(),now,EventKind.CurrencyDeposit,EventResult.Success,1,1,
                Currency:new CurrencyChange(tx,1,1,0,1,1,CurrencyReason.QuestReward)));
        }
        var store=new CaptureStore();
        var opt=new CollectorOptions {Scope="Group",GroupId=1,Directory=root,ConnectionStringEnvironment="TEST_ONLY",BatchSize=2};
        var collector=new FileCollector(opt,store,Console.WriteLine);
        Check(await collector.ScanAsync(default)==0 && store.Rows.Count==12,"all ten categories plus legacy currency and failed enhancement");
        Check(store.Rows.Values.Count(r=>r.Envelope.EventVersion==2)==11,"v2 count");
        Check(store.Rows.Values.Where(r=>r.Envelope.Event.Economy!=null).All(r=>r.Envelope.Event.Economy!.TransactionId==tx),"shared transaction ID");
        Check(await collector.ScanAsync(default)==0 && store.Rows.Count==12,"repeat checkpoint");
        var gold=Directory.GetFiles(run,"GOLD-*.jsonl").Single();
        var duplicate=Path.Combine(run,Path.GetFileNameWithoutExtension(gold)+"_0001.jsonl");
        File.Copy(gold,duplicate);
        Check(await collector.ScanAsync(default)==0 && store.Rows.Count==12,"duplicate file event ID");
        var wrong=Path.Combine(run,Path.GetFileName(gold).Replace("GOLD-","ITEM-").Replace(".jsonl","_0002.jsonl"));
        File.Copy(gold,wrong);
        Check(await collector.ScanAsync(default)==1 && store.Rows.Count==12,"wrong category file rejected");
        File.Delete(wrong);
        // Simulate offline active-file recovery with valid v2 bytes and truncated tail.
        var itemPath=Directory.GetFiles(run,"ITEM-*.jsonl").Single();
        var recoveryPath=Path.Combine(run,Path.GetFileNameWithoutExtension(itemPath)+"_0001.jsonl.writing");
        File.Copy(itemPath,recoveryPath);
        File.AppendAllText(recoveryPath,"{");
        var recovered=EventFileRecovery.RecoverRunDetailed(run);
        Check(recovered.Published==1 && recovered.Quarantined==1,"v2 offline recovery");
        Check(await collector.ScanAsync(default)==0 && store.Rows.Count==12,"recovered v2 deduplicated");
        // v3 observations are independent of v1/v2 committed economy rows.
        var observation = new GameplayObservation(GameplayActionReason.EquipmentEnhance, GameplayOutcome.EnhanceFailed,
            9, 10, 12, 3, 4, 0, [new(GameplayAssetKind.Currency,1,100,90),new(GameplayAssetKind.Item,25,3,2)],
            [new(GameplayEquipmentField.EnhanceFailStreak,0,1,2)]);
        var observed = new ServiceEvent(Guid.NewGuid(),now,EventKind.GameplayObserved,EventResult.Normal,
            CharacterId:1,CorrelationId:Guid.NewGuid(),TransportSessionId:7,Gameplay:observation);
        EventLogFormat.ValidateEnvelope(new(3,src,observed));
        Check(EventLogFormat.Version(observed)==3 && EventLogFormat.Prefix(observed.Category)=="GAMEPLAY","v3 observation route");
        Reject(()=>EventLogFormat.ValidateEnvelope(new(2,src,observed)),"reject v3 in v2");
        Reject(()=>EventLogFormat.ValidateEnvelope(new(3,src with {ServerRole="GatewayServer",ZoneId=0},observed)),"reject v3 gateway source");
        Reject(()=>EventLogFormat.ValidateEnvelope(new(3,src with {GroupId=0},observed)),"reject v3 global source");
        Reject(()=>(observed with {Economy=changes[0]}).Validate(),"reject mixing committed and observed");
        Reject(()=>(observed with {Gameplay=observation with {Assets=[],Equipment=[]}}).Validate(),"reject no-change observation");
        Reject(()=>(observed with {Gameplay=observation with {Assets=[new(GameplayAssetKind.Currency,1,2,1),new(GameplayAssetKind.Currency,1,1,0)]}}).Validate(),"reject duplicate observed asset");
        Reject(()=>(observed with {Gameplay=observation with {OwnershipEpoch=0}}).Validate(),"reject missing ownership epoch");
        Check(!JsonSerializer.Serialize(new EventEnvelope(2,src,good),EventLogFormat.Json).Contains("\"Gameplay\""),"v2 serialization omits observation");
        string observedRun;
        await using (var writer = new EventFileWriter(producer,src with {RunId=Guid.NewGuid()}))
        {
            observedRun=writer.RunDirectory;
            await writer.WriteAsync(observed);
        }
        Check(await collector.ScanAsync(default)==0 && store.Rows.Count==13 &&
            store.Rows.Values.Count(r=>r.Envelope.EventVersion==2)==11,"v3 collection preserves v2 count");
        var observedPath=Directory.GetFiles(observedRun,"GAMEPLAY-*.jsonl").Single();
        var observedCopy=Path.Combine(observedRun,Path.GetFileNameWithoutExtension(observedPath)+"_0001.jsonl");
        File.Copy(observedPath,observedCopy);
        Check(await collector.ScanAsync(default)==0 && store.Rows.Count==13,"v3 replay deduplicated");
        // Durable holding lifecycle and deterministic versioned transaction identity.
        byte[] hash = System.Security.Cryptography.SHA256.HashData("payload"u8);
        var saveTx = SaveTransactionIdentity.Create(1,1,9,4,1,hash);
        Check(saveTx==SaveTransactionIdentity.Create(1,1,9,4,1,hash) &&
            saveTx!=SaveTransactionIdentity.Create(2,1,9,4,1,hash) &&
            saveTx!=SaveTransactionIdentity.Create(1,1,9,5,1,hash),"exact save transaction identity");
        Reject(()=>SaveTransactionIdentity.Create(1,1,0,0,1,hash),"legacy has no save identity");
        var holdings=EquipmentHolding.Decode([6,0,0,0,0],[2,0,0,0,0],[0,2,0,0,0,0],1,1);
        Check(holdings.Count==3 && holdings[new(EquipmentHoldingCategory.Equipment,0,2)] &&
            !holdings[new(EquipmentHoldingCategory.Equipment,0,1)] &&
            holdings[new(EquipmentHoldingCategory.Accessory,1,1)],"owned holdings decoded without item IDs");
        Reject(()=>EquipmentHolding.Decode([2,0,0,0,0],[2,0,0,0,0],new byte[6],0,0),"reject worn but not owned");
        var holding=new EquipmentOwnershipAudit(saveTx,50,9,4,100,EquipmentHoldingCategory.Equipment,0,2,
            EquipmentHoldingOperation.Baseline,null,true);
        var holdingEvent=new ServiceEvent(Guid.NewGuid(),now,EventKind.EquipmentOwnershipRecorded,EventResult.Success,1,1,EquipmentOwnership:holding);
        EventLogFormat.ValidateEnvelope(new(4,src,holdingEvent));
        Check(EventLogFormat.Version(holdingEvent)==4 && EventLogFormat.Prefix(holdingEvent.Category)=="EQUIP_OWNERSHIP","v4 holding route");
        Reject(()=>EventLogFormat.ValidateEnvelope(new(3,src,holdingEvent)),"reject v4 version mismatch");
        Reject(()=>EventLogFormat.ValidateEnvelope(new(4,src with {GroupId=0},holdingEvent)),"reject global holding");
        Reject(()=>(holdingEvent with {Gameplay=observation}).Validate(),"reject mixing v4 with v3");
        Reject(()=>(holdingEvent with {EquipmentOwnership=holding with {Operation=EquipmentHoldingOperation.Retired}}).Validate(),"reject invalid lifecycle");
        Reject(()=>(holdingEvent with {EquipmentOwnership=holding with {Tier=7}}).Validate(),"reject invalid tier");
        string holdingRun;
        await using (var writer=new EventFileWriter(producer,src with {RunId=Guid.NewGuid()}))
        {
            holdingRun=writer.RunDirectory;
            await writer.WriteAsync(holdingEvent);
        }
        Check(await collector.ScanAsync(default)==0 && store.Rows.Count==14 &&
            store.Rows.Values.Count(r=>r.Envelope.EventVersion==2)==11,"v4 collection without altering v2");
        var holdingPath=Directory.GetFiles(holdingRun,"EQUIP_OWNERSHIP-*.jsonl").Single();
        File.Copy(holdingPath,Path.Combine(holdingRun,Path.GetFileNameWithoutExtension(holdingPath)+"_0001.jsonl"));
        Check(await collector.ScanAsync(default)==0 && store.Rows.Count==14,"v4 replay deduplicated");
        var b5=new SaveAssetAmount[] { new(GameplayAssetKind.Currency,1,10) };
        var a5=new SaveAssetAmount[] { new(GameplayAssetKind.Currency,1,15) };
        var action5=new SaveReasonAction(Guid.NewGuid(),GameplayActionReason.MonsterReward,GameplayOutcome.Observed,7,
            [new(GameplayAssetKind.Currency,1,10,15)]);
        var candidate5=new SaveReasonEvidence(SaveReasonStage.Candidate,9,4,5,b5,a5,[action5]);
        var committed5=new SaveReasonEvidence(SaveReasonStage.Committed,9,4,5,b5,a5,[],saveTx,51);
        var event5=new ServiceEvent(Guid.NewGuid(),now,EventKind.SaveReasonCandidate,EventResult.Normal,CharacterId:1,SaveReason:candidate5);
        var commit5=new ServiceEvent(Guid.NewGuid(),now,EventKind.SaveReasonCommitted,EventResult.Success,1,1,SaveReason:committed5);
        var gw5=src with {ServerRole="GatewayServer",ZoneId=0,RunId=Guid.NewGuid()};
        EventLogFormat.ValidateEnvelope(new(5,src,event5));
        EventLogFormat.ValidateEnvelope(new(5,gw5,commit5));
        Check(candidate5.ReplayMatches() && EventLogFormat.Version(event5)==5 &&
            EventLogFormat.Prefix(event5.Category)=="SAVE_EVIDENCE","v5 exact replay route");
        Reject(()=>EventLogFormat.ValidateEnvelope(new(5,gw5,event5)),"reject v5 candidate from gateway");
        Reject(()=>EventLogFormat.ValidateEnvelope(new(5,src,commit5)),"reject v5 commit from zone");
        Reject(()=>(event5 with {SaveReason=candidate5 with {After=b5}}).Validate(),"reject incomplete v5 chain");
        Reject(()=>(event5 with {SaveReason=candidate5 with {Actions=[action5,action5]}}).Validate(),"reject repeated v5 correlation");
        Reject(()=>(event5 with {SaveReason=candidate5 with {TransactionId=saveTx}}).Validate(),"reject v5 candidate transaction claim");
        Check((candidate5 with {After=b5,Actions=[action5,new(Guid.NewGuid(),GameplayActionReason.ShopPurchase,
            GameplayOutcome.Observed,null,[new(GameplayAssetKind.Currency,1,15,10)])]}).ReplayMatches(),"v5 net-zero chain");
        await using (var writer=new EventFileWriter(producer,src with {RunId=Guid.NewGuid()}))
            await writer.WriteAsync(event5);
        await using (var writer=new EventFileWriter(producer,gw5))
            await writer.WriteAsync(commit5);
        Check(await collector.ScanAsync(default)==0 && store.Rows.Count==16 &&
            store.Rows.Values.Count(r=>r.Envelope.EventVersion==2)==11,"v5 collection without altering v2");
        var otherStore=new CaptureStore();
        Check(await new FileCollector(opt with {GroupId=2},otherStore,Console.WriteLine).ScanAsync(default)==0 && otherStore.Rows.Count==0,"other group isolated");
    }
}
