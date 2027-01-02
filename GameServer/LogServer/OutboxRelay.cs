using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Core.EventLog;
using MySqlConnector;

namespace Game.LogServer;

public sealed record RelayOptions
{
    public int GroupId { get; init; }
    public string Directory { get; init; } = "";
    public string ConnectionStringEnvironment { get; init; } = "";
    public string ExpectedDatabase { get; init; } = "";
    public int BatchSize { get; init; } = 100;
    public int PollIntervalMs { get; init; } = 2000;
    public string? StopFile { get; init; }
    public static RelayOptions Load(string path)
    {
        var o=JsonSerializer.Deserialize<RelayOptions>(File.ReadAllText(path),new JsonSerializerOptions
            {UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow}) ?? throw new InvalidDataException("Missing relay config.");
        if(o.GroupId<=0 || !Path.IsPathFullyQualified(Environment.ExpandEnvironmentVariables(o.Directory)) ||
           string.IsNullOrWhiteSpace(o.ConnectionStringEnvironment) || string.IsNullOrWhiteSpace(o.ExpectedDatabase) ||
           (o.StopFile != null && !Path.IsPathFullyQualified(o.StopFile)) || o.BatchSize is <1 or >1000 || o.PollIntervalMs is <250 or >60000)
            throw new InvalidDataException("Invalid relay configuration.");
        return o;
    }
}

// Relay is a separate process mode, not a direct GameDB-to-LogDB transfer.
// The durable payload and source RunId are never regenerated on retries.
public sealed class OutboxRelay(RelayOptions options,string connectionString)
{
    private sealed record Pending(long Id,string EventId,int GroupId,byte[] Payload,byte[] Hash);
    private async Task<MySqlConnection> OpenAsync(CancellationToken ct)
    {
        var b=new MySqlConnectionStringBuilder(connectionString){ConnectionTimeout=10,DefaultCommandTimeout=30};
        if(b.Database!=options.ExpectedDatabase)throw new InvalidDataException("Relay database name mismatch.");
        var db=new MySqlConnection(b.ConnectionString);
        try
        {
            await db.OpenAsync(ct);
            using var cmd=new MySqlCommand("SELECT COUNT(*) FROM economy_audit_scope WHERE singleton=1 AND group_id=@g AND feature_version=1",db);
            cmd.Parameters.AddWithValue("@g",options.GroupId);
            if(Convert.ToInt64(await cmd.ExecuteScalarAsync(ct))!=1)throw new InvalidDataException("Relay group/schema mismatch.");
            return db;
        }
        catch {await db.DisposeAsync();throw;}
    }

    public async Task VerifyAsync(CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        using var cmd = new MySqlCommand("""
            SELECT o.outbox_id,o.event_id,o.payload,o.payload_hash,o.published_utc,l.group_id
            FROM economy_event_outbox o JOIN economy_save_ledger l ON l.ledger_id=o.ledger_id LIMIT 0
            """,db);
        using var reader = await cmd.ExecuteReaderAsync(ct);
    }

    public async Task RunAsync(bool once,bool replay,CancellationToken ct)
    {
        long cursor=0;
        do
        {
            ct.ThrowIfCancellationRequested();
            await using var db=await OpenAsync(ct);
            var rows=new List<Pending>();
            // Bound payload size before allocating. Current v2 snapshots are much smaller than 64 KiB.
            using(var cmd=new MySqlCommand("""
                SELECT o.outbox_id,o.event_id,l.group_id,
                    CASE WHEN OCTET_LENGTH(o.payload)<65536 THEN o.payload ELSE NULL END,o.payload_hash
                FROM economy_event_outbox o JOIN economy_save_ledger l ON l.ledger_id=o.ledger_id
                WHERE o.outbox_id>@cursor
                """+(replay?"":" AND o.published_utc IS NULL")+" ORDER BY o.outbox_id LIMIT @limit",db))
            {
                cmd.Parameters.AddWithValue("@cursor",cursor);
                cmd.Parameters.AddWithValue("@limit",options.BatchSize);
                using var reader=await cmd.ExecuteReaderAsync(ct);
                while(await reader.ReadAsync(ct))
                {
                    if(reader.IsDBNull(3))throw new InvalidDataException("Oversized outbox payload.");
                    rows.Add(new(reader.GetInt64(0),reader.GetString(1),reader.GetInt32(2),(byte[])reader.GetValue(3),(byte[])reader.GetValue(4)));
                }
            }
            foreach(var row in rows)
            {
                ct.ThrowIfCancellationRequested();
                Publish(row,ct);
                using var ack=new MySqlCommand("""
                    UPDATE economy_event_outbox SET published_utc=UTC_TIMESTAMP(6)
                    WHERE outbox_id=@id AND payload_hash=@hash AND published_utc IS NULL
                    """,db);
                ack.Parameters.AddWithValue("@id",row.Id);
                ack.Parameters.AddWithValue("@hash",row.Hash);
                await ack.ExecuteNonQueryAsync(ct);
                cursor=row.Id;
            }
            if(rows.Count>0)continue;
            if(once||replay)return;
            // A later-committing transaction may have a smaller auto-increment ID.
            // Restart the pending scan from zero each cycle.
            cursor=0;
            await Task.Delay(options.PollIntervalMs,ct);
        }while(true);
    }

    private void Publish(Pending row,CancellationToken ct)
    {
        if(row.GroupId!=options.GroupId || row.Id<=0 ||
           !CryptographicOperations.FixedTimeEquals(SHA256.HashData(row.Payload),row.Hash))
            throw new InvalidDataException("Outbox payload identity mismatch.");
        var env=JsonSerializer.Deserialize<EventEnvelope>(row.Payload,EventLogFormat.Json) ?? throw new InvalidDataException("Missing event.");
        EventLogFormat.ValidateEnvelope(env);
        if((env.EventVersion is not (2 or 4) && !(env.EventVersion == 5 && env.Event.SaveReason?.Stage == SaveReasonStage.Committed)) || env.Source.GroupId!=options.GroupId || env.Event.EventId.ToString("D")!=row.EventId)
            throw new InvalidDataException("Outbox routing mismatch.");
        string root=Path.GetFullPath(Environment.ExpandEnvironmentVariables(options.Directory));
        var s=env.Source;
        string folder=Path.Combine(root,FormattableString.Invariant($"Group{s.GroupId:D2}"),s.ServerRole,
            FormattableString.Invariant($"Channel{s.ChannelId:D2}-Zone{s.ZoneId:D2}-Instance{s.InstanceId:D2}"),$"Run-{s.RunId:N}");
        EnsureExistingAncestorsNotLinks(folder);
        Directory.CreateDirectory(folder);
        EnsureExistingAncestorsNotLinks(folder);
        string name=EventLogFormat.Prefix(env.Event.Category)+"-"+env.Event.TimestampUtc.ToString("yyyyMMdd",CultureInfo.InvariantCulture)
            +"_"+row.Id.ToString("D4",CultureInfo.InvariantCulture)+".jsonl";
        string target=Path.Combine(folder,name), temp=target+"."+Guid.NewGuid().ToString("N")+".relaytmp";
        byte[] expected=new byte[row.Payload.Length+1];
        row.Payload.CopyTo(expected,0);expected[^1]=10;
        if(File.Exists(target)){VerifyExisting(target,expected);return;}
        try
        {
            using(var output=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {output.Write(expected);output.Flush(true);}
            ct.ThrowIfCancellationRequested();
            try {File.Move(temp,target);}
            catch(IOException) when(File.Exists(target)){VerifyExisting(target,expected);}
        }
        finally {if(File.Exists(temp))File.Delete(temp);}
    }

    internal static void FileSelfTest(string root)
    {
        root=Path.Combine(root,"relay");
        Directory.CreateDirectory(root);
        var relay=new OutboxRelay(new RelayOptions {GroupId=1,Directory=root,ExpectedDatabase="test",ConnectionStringEnvironment="TEST"}, "");
        var change=new CurrencyMovement(Guid.NewGuid(),1,CurrencyType.Gold,AssetOperation.Gain,AssetFlowType.Correction,
            CurrencyReason.SnapshotReconciliation,1,0,1);
        var e=new ServiceEvent(Guid.NewGuid(),DateTimeOffset.UtcNow,EventKind.CurrencyMovement,EventResult.Success,1,1,Economy:change);
        var src=EventSource.Create(EventServerRole.GatewayServer,1,1,0,101,Guid.NewGuid());
        byte[] payload=JsonSerializer.SerializeToUtf8Bytes(new EventEnvelope(2,src,e),EventLogFormat.Json);
        var row=new Pending(1,e.EventId.ToString("D"),1,payload,SHA256.HashData(payload));
        relay.Publish(row,default);
        relay.Publish(row,default);
        var path=Directory.GetFiles(root,"*.jsonl",SearchOption.AllDirectories).Single();
        if(!File.ReadAllBytes(path).SequenceEqual(payload.Append((byte)10)))throw new InvalidOperationException("Relay byte mismatch.");
        bool rejected=false;
        try{relay.Publish(row with {GroupId=2},default);}catch(InvalidDataException){rejected=true;}
        if(!rejected)throw new InvalidOperationException("Relay cross-group accepted.");
        File.AppendAllText(path,"corrupt");
        rejected=false;
        try{relay.Publish(row,default);}catch(InvalidDataException){rejected=true;}
        if(!rejected)throw new InvalidOperationException("Relay conflict accepted.");
        var holding=new EquipmentOwnershipAudit(Guid.NewGuid(),2,1,2,10,EquipmentHoldingCategory.Equipment,0,1,
            EquipmentHoldingOperation.Acquired,null,false);
        var holdingEvent=new ServiceEvent(Guid.NewGuid(),DateTimeOffset.UtcNow,EventKind.EquipmentOwnershipRecorded,
            EventResult.Success,1,1,EquipmentOwnership:holding);
        byte[] holdingPayload=JsonSerializer.SerializeToUtf8Bytes(new EventEnvelope(4,src,holdingEvent),EventLogFormat.Json);
        var holdingRow=new Pending(2,holdingEvent.EventId.ToString("D"),1,holdingPayload,SHA256.HashData(holdingPayload));
        relay.Publish(holdingRow,default);
        relay.Publish(holdingRow,default);
        var holdingPath=Directory.GetFiles(root,"EQUIP_OWNERSHIP-*.jsonl",SearchOption.AllDirectories).Single();
        if(!File.ReadAllBytes(holdingPath).SequenceEqual(holdingPayload.Append((byte)10)))throw new InvalidOperationException("Holding relay byte mismatch.");
        Console.WriteLine("PASS relay v4 holding sealed file and replay");
        Console.WriteLine("PASS relay sealed file, replay, scope, immutable conflict");
    }

    private static void VerifyExisting(string target,byte[] expected)
    {
        EnsureExistingAncestorsNotLinks(target);
        using var file=new FileStream(target,FileMode.Open,FileAccess.Read,FileShare.Read);
        if(file.Length!=expected.Length)throw new InvalidDataException("Outbox file conflict.");
        var bytes=new byte[expected.Length];
        file.ReadExactly(bytes);
        if(!bytes.AsSpan().SequenceEqual(expected))throw new InvalidDataException("Outbox file conflict.");
    }
    private static void EnsureExistingAncestorsNotLinks(string path)
    {
        for(string? p=path;p!=null;p=Path.GetDirectoryName(p))
        {
            if(!File.Exists(p)&&!Directory.Exists(p))continue;
            if((File.GetAttributes(p)&FileAttributes.ReparsePoint)!=0)throw new InvalidDataException("Linked spool path.");
        }
    }
}
