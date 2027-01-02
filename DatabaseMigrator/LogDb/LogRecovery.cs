using System.Data;
using System.Security.Cryptography;
using System.Text.Json;
using Game.LogServer;
using MySqlConnector;

internal static partial class LogDbCommands
{
    private sealed record Preview(FileIdentity File, Checkpoint Cursor, long Lines, int Unique, int Missing,
        int MissingReceipts, bool Numeric, bool Boundary, string Inventory)
    {
        internal bool Verified => Missing == 0 && MissingReceipts == 0 && Cursor == new Checkpoint(File.Length, Lines, true);
    }

    // Only the collector's in-memory cursor starts at zero. No SQL writes in this adapter.
    private sealed class Inspector(MySqlConnection db, MySqlTransaction tx, int group, bool numeric,
        IncrementalHash inventory) : ILogStore
    {
        private readonly Dictionary<Guid,byte[]> seen = new();
        private FileIdentity file = null!;
        private Checkpoint cursor = null!;
        private long lines;
        private int missing, missingReceipts;
        private bool boundary;

        public Task VerifyScopeAsync(CancellationToken ct) => Task.CompletedTask;
        public async Task<Checkpoint> ReadAsync(FileIdentity f, CancellationToken ct)
        {
            file = f;
            cursor = await MySqlLogStore.ReadCheckpointAsync(db,tx,f,false,ct);
            boundary = cursor == new Checkpoint(0,0,false);
            return new(0,0,false);
        }

        public async Task<bool> CommitAsync(FileIdentity f, Checkpoint position, IReadOnlyList<LogRow> rows, CancellationToken ct)
        {
            var batch = new Dictionary<Guid,byte[]>();
            foreach (var row in rows)
            {
                lines++;
                if (cursor.Offset == row.EndOffset && cursor.Count == lines && cursor.Complete == (row.EndOffset == f.Length))
                    boundary = true;
                var id = row.Envelope.Event.EventId;
                if (seen.TryGetValue(id,out var old))
                {
                    if (!old.SequenceEqual(row.Hash)) throw new InvalidDataException("Duplicate EventId conflict.");
                    continue;
                }
                if (seen.Count >= 500000) throw new InvalidDataException("Recovery file exceeds ID limit.");
                seen.Add(id,row.Hash);
                batch.Add(id,row.Hash);
            }
            if (batch.Count == 0) return true;
            using var cmd = new MySqlCommand { Connection=db, Transaction=tx };
            var keys = batch.Keys.Select((id,i) => {
                string key = "@e"+i;
                cmd.Parameters.AddWithValue(key,id.ToString("D"));
                return key;
            }).ToArray();
            string receipt = numeric ? "CASE WHEN r.event_id IS NULL THEN 0 WHEN "+NumericLogProjection.ReceiptMatch+" THEN 1 ELSE -1 END" : "1";
            string join = numeric ? " LEFT JOIN log_event_receipts r ON "+NumericLogProjection.ReceiptJoin : "";
            cmd.CommandText = "SELECT e.event_id,e.group_id,e.payload_hash,"+receipt+" FROM log_events e"+join+
                " WHERE e.event_id IN ("+string.Join(",",keys)+")";
            var present = new Dictionary<Guid,int>();
            using (var reader = await cmd.ExecuteReaderAsync(ct))
            {
                while (await reader.ReadAsync(ct))
                {
                    var id = reader.GetGuid(0);
                    int state = reader.GetInt32(3);
                    if (reader.GetInt32(1)!=group || !batch[id].SequenceEqual((byte[])reader.GetValue(2)) || state < 0)
                        throw new InvalidDataException("Event or numeric receipt conflict.");
                    present.Add(id,state);
                    if (state==0) missingReceipts++;
                }
            }
            if (numeric && present.Count < batch.Count)
            {
                cmd.CommandText = "SELECT COUNT(*) FROM log_event_receipts WHERE event_id IN ("+
                    string.Join(",",keys.Select(k=>"UNHEX(REPLACE("+k+",'-',''))"))+")";
                if (Convert.ToInt64(await cmd.ExecuteScalarAsync(ct)) != present.Values.Sum())
                    throw new InvalidDataException("Orphan receipt.");
            }
            missing += batch.Count-present.Count;
            foreach (var id in batch.Keys)
                inventory.AppendData(new byte[]{(byte)(present.TryGetValue(id,out int value)?value+1:0)});
            return true;
        }

        internal Preview Finish() => new(file,cursor,lines,seen.Count,missing,missingReceipts,numeric,boundary,
            Convert.ToHexString(inventory.GetHashAndReset()));
    }

    private sealed class Replay(MySqlLogStore writer, Preview plan, MySqlConnection gate) : ILogStore
    {
        public Task VerifyScopeAsync(CancellationToken ct) => writer.VerifyScopeAsync(ct);
        public Task<Checkpoint> ReadAsync(FileIdentity f,CancellationToken ct)
        {
            if (f.RelativePath!=plan.File.RelativePath || !f.Hash.SequenceEqual(plan.File.Hash) || f.Length!=plan.File.Length)
                throw new InvalidDataException("Source changed.");
            return Task.FromResult(new Checkpoint(0,0,false));
        }
        public async Task<bool> CommitAsync(FileIdentity f,Checkpoint position,IReadOnlyList<LogRow> rows,CancellationToken ct)
        {
            if (!await gate.PingAsync(ct)) throw new IOException("Lock connection lost.");
            if (!await writer.ReplayBatchAsync(f,position,rows,plan.Cursor,ct))
                throw new InvalidOperationException("Concurrent checkpoint change.");
            return true;
        }
    }

    private static async Task<Preview> InspectAsync(CollectorOptions opt,string source,CancellationToken ct)
    {
        await using var db = await LogDbReadAccess.Open(opt,ct);
        await using var tx = await db.BeginTransactionAsync(IsolationLevel.RepeatableRead,true,ct);
        bool numeric = await NumericLogProjection.IsReadyAsync(db,tx,opt.GroupId,ct);
        if (opt.RequireNumericProjection && !numeric) throw new InvalidDataException("Missing numeric schema.");
        using var inventory = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var check = new Inspector(db,tx,opt.GroupId,numeric,inventory);
        await new FileCollector(opt,check,_=>{}).ImportAsync(source,ct);
        await tx.CommitAsync(ct);
        return check.Finish();
    }

    private static async Task RestoreCopyAsync(CollectorOptions opt,FileStream input,FileIdentity file,CancellationToken ct)
    {
        string destination = ArchiveSafety.CreateParents(opt.Root,file.RelativePath);
        string temp = destination+"."+Guid.NewGuid().ToString("N")+".restore.tmp";
        bool owned = false;
        try
        {
            await using (var output = new FileStream(temp,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None))
            {
                owned = true;
                await input.CopyToAsync(output,ct);
                output.Flush(true);
                output.Position = 0;
                if (!(await SHA256.HashDataAsync(output,ct)).SequenceEqual(file.Hash)) throw new IOException("Copy mismatch.");
            }
            ct.ThrowIfCancellationRequested();
            ArchiveSafety.RequirePlainFile(temp);
            ArchiveSafety.RequireAbsent(destination);
            File.Move(temp,destination,false);
            owned = false;
        }
        finally { if (owned) File.Delete(temp); }
    }

    private static async Task<int> RecoverAsync(string[] args)
    {
        bool restore = args[0]=="--recover-quarantine";
        int n = restore ? 4 : 3;
        bool apply = args.Length==n+5;
        if ((!apply && args.Length!=n+2) || args[^2]!="--server-root" ||
            (apply && (args[n]!="--apply" || args[n+2]!="--offline"))) throw new ArgumentException();
        string root = Path.GetFullPath(args[^1]), config = Path.GetFullPath(args[1]);
        var opt = CollectorOptions.Load(config);
        if (!Path.IsPathFullyQualified(Environment.ExpandEnvironmentVariables(opt.Directory))) throw new ArgumentException();
        ValidateTarget(opt,root,false,false);
        var target = LogDbOperations.Targets(root).Single(t=>t.Group==opt.GroupId && t.Database==opt.ExpectedDatabase);
        string relative = args[2].Replace('\\','/');
        string destination = AuditFileArchive.ValidateRelative(opt,relative);
        var scan = restore ? opt with {Directory=ArchiveSafety.Outside(opt.Root,args[3])} : opt;
        string source = AuditFileArchive.ValidateRelative(scan,relative);
        using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(30));
        var ct = stop.Token;
        using var offline = apply ? AcquireOffline(root,opt,config) : null;
        using var journal = apply ? LogDbOperations.StartJournal(root,opt,args[0],Convert.ToHexString(
            SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(relative)))) : null;
        await using var gate = apply ? await LogDbReadAccess.Open(opt,ct) : null;
        if (gate!=null) await LogDbBackup.Lock(gate,target,ct);
        ArchiveSafety.RequireDirectory(opt.Root);
        if (restore) ArchiveSafety.RequireAbsent(destination);
        ArchiveSafety.RequirePlainFile(source);
        using var hold = new FileStream(source,FileMode.Open,FileAccess.Read,FileShare.Read);
        Console.WriteLine($"Scope={opt.ScopeFolder} database={target.Database} mode={args[0]}");
        Preview p;
        try { p = await InspectAsync(scan,source,ct); }
        catch (InvalidDataException ex)
        {
            Console.Error.WriteLine(ex.Message switch {
                "Immutable file identity conflict." => "Checkpoint file identity mismatch. Retrieve the original sealed file.",
                "Duplicate EventId conflict." => "Conflicting EventId inside the source.",
                "Event or numeric receipt conflict." => "Stored hash, group or receipt mismatch.",
                "Orphan receipt." => "Orphan numeric receipt. Inspect the backup before repair.",
                "Recovery file exceeds ID limit." => "More than 500000 unique events.",
                _ => "Check source format, scope, file limits and schema."
            });
            return 2;
        }
        Console.WriteLine($"Lines={p.Lines} unique={p.Unique} duplicates={p.Lines-p.Unique} existing={p.Unique-p.Missing} missing={p.Missing} missingReceipts={p.MissingReceipts}");
        Console.WriteLine($"Cursor={p.Cursor.Offset}/{p.File.Length} rows={p.Cursor.Count} complete={p.Cursor.Complete} boundary={p.Boundary}");
        if (restore && !p.Verified) { Console.Error.WriteLine("Restore requires a matching complete checkpoint and verified records."); return 2; }
        string token = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new { Mode=args[0],root,config,source,destination,target.Host,target.Port,target.Database,opt,p })));
        if (!apply) { Console.WriteLine("PLAN="+token); return 0; }
        if (token!=args[n+1]) { Console.Error.WriteLine("Plan changed. Preview again."); return 2; }
        if (!await gate!.PingAsync(ct)) throw new IOException("Lock connection lost.");
        Console.WriteLine(restore?"Restoring verified copy...":"Replaying batches from zero...");
        if (restore) await RestoreCopyAsync(opt,hold,p.File,ct);
        else
        {
            var writer = new MySqlLogStore(opt,LogDbOperations.Connection(target,"writer").ConnectionString);
            await new FileCollector(opt,new Replay(writer,p,gate!),_=>{}).ImportAsync(source,ct);
        }
        Console.WriteLine("Checking committed state...");
        var after = await InspectAsync(opt,destination,ct);
        if (!after.Verified || !after.File.Hash.SequenceEqual(p.File.Hash) || after.Lines!=p.Lines)
            throw new InvalidDataException("Post-check failed.");
        journal!.Complete(true);
        Console.WriteLine("Verified events, receipts where enabled, and final checkpoint.");
        return 0;
    }
}
