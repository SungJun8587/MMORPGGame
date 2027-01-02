using Core.EventLog;

namespace Game.LogServer;

internal static class CollectorSelfTest
{
    private sealed class MemoryStore : ILogStore
    {
        private readonly Dictionary<string,(FileIdentity File,Checkpoint Point)> files = new();
        private readonly Dictionary<Guid,byte[]> events = new();
        public int Count => events.Count;
        public bool FailNextSecondBatch;
        public Task VerifyScopeAsync(CancellationToken ct) => Task.CompletedTask;
        public Task<Checkpoint> ReadAsync(FileIdentity file, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (!files.TryGetValue(Convert.ToHexString(file.Id), out var saved)) return Task.FromResult(new Checkpoint(0,0,false));
            if (!saved.File.Hash.SequenceEqual(file.Hash) || saved.File.Length != file.Length)
                throw new InvalidDataException("File conflict.");
            return Task.FromResult(saved.Point);
        }
        public async Task<bool> CommitAsync(FileIdentity file, Checkpoint expected, IReadOnlyList<LogRow> rows, CancellationToken ct)
        {
            if (await ReadAsync(file,ct) != expected) return false;
            if (FailNextSecondBatch && expected.Count > 0)
            { FailNextSecondBatch = false; throw new IOException("Injected transaction failure."); }
            var staged = new Dictionary<Guid,byte[]>(events);
            foreach(var row in rows)
            {
                Guid id = row.Envelope.Event.EventId;
                if (staged.TryGetValue(id,out var hash) && !hash.SequenceEqual(row.Hash)) throw new InvalidDataException("Event conflict.");
                staged[id] = row.Hash;
            }
            foreach(var pair in staged) events[pair.Key] = pair.Value;
            long offset = rows[^1].EndOffset;
            files[Convert.ToHexString(file.Id)] = (file,new Checkpoint(offset,expected.Count+rows.Count,offset==file.Length));
            return true;
        }
    }
    private static void Require(bool ok, string name)
    {
        if (!ok) throw new InvalidOperationException(name);
        Console.WriteLine("PASS " + name);
    }

    public static async Task<int> RunAsync()
    {
        string root = Path.Combine(Path.GetTempPath(),"logserver-test-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var options = new CollectorOptions { Scope="Global", GroupId=0, Directory=root, ConnectionStringEnvironment="TEST_ONLY", BatchSize=1 };
            options.Validate();
            var source = new EventSource("AccountServer",0,0,0,1,Guid.NewGuid());
            var producer = new EventLogOptions { Directory=root, BatchSize=1, RotationIntervalMs=60000 };
            var first = new ServiceEvent(Guid.NewGuid(),DateTimeOffset.UtcNow,EventKind.RegistrationSucceeded,EventResult.Success,1);
            var second = first with { EventId=Guid.NewGuid(), AccountId=2 };
            string run;
            var store = new MemoryStore { FailNextSecondBatch=true };
            var collector = new FileCollector(options,store,Console.WriteLine);
            await using(var writer=new EventFileWriter(producer,source))
            {
                run=writer.RunDirectory;
                await writer.WriteAsync(first);
                await writer.WriteAsync(second);
                Require(await collector.ScanAsync(default)==0 && store.Count==0,"active files ignored");
            }
            var path = Directory.GetFiles(run,"*.jsonl").Single();
            Require(await collector.ScanAsync(default)==1 && store.Count==1,"injected interruption");
            Require(await new FileCollector(options,store,Console.WriteLine).ScanAsync(default)==0 && store.Count==2,"resume");
            Require(await collector.ScanAsync(default)==0 && store.Count==2,"completed replay");
            var copy=Path.Combine(run,Path.GetFileNameWithoutExtension(path)+"_0001.jsonl");
            File.Copy(path,copy);
            Require(await collector.ScanAsync(default)==0 && store.Count==2,"duplicate event IDs");
            string malformed=Path.Combine(run,Path.GetFileNameWithoutExtension(path)+"_0002.jsonl");
            File.Copy(path,malformed);
            File.AppendAllText(malformed,"{");
            Require(await collector.ScanAsync(default)==1 && store.Count==2,"invalid final record rejected");
            File.Delete(malformed);
            // Same event ID with different payload in a different sealed segment.
            var changed=Path.Combine(run,Path.GetFileNameWithoutExtension(path)+"_0003.jsonl");
            File.WriteAllText(changed,File.ReadAllLines(path)[0].Replace("\"AccountId\":1", "\"AccountId\":99")+"\n");
            Require(await collector.ScanAsync(default)==1 && store.Count==2,"event ID conflict");
            File.Delete(changed);
            File.AppendAllText(copy,"\n");
            Require(await collector.ScanAsync(default)==1 && store.Count==2,"sealed file modification rejected");
            await using(var writer=new EventFileWriter(producer,new EventSource("ZoneServer",1,1,1,1,Guid.NewGuid())))
                await writer.WriteAsync(new ServiceEvent(Guid.NewGuid(),DateTimeOffset.UtcNow,EventKind.ZoneEntered,EventResult.Success,1,1,Guid.NewGuid()));
            Require(await collector.ScanAsync(default)==1 && store.Count==2,"group isolation");
            var groupStore=new MemoryStore();
            var group=new FileCollector(options with {Scope="Group",GroupId=1},groupStore,Console.WriteLine);
            Require(await group.ScanAsync(default)==0 && groupStore.Count==1,"group ingestion");
            using var cancelled=new CancellationTokenSource(); cancelled.Cancel();
            bool cancelledOk=false;
            try { await collector.ScanAsync(cancelled.Token); } catch(OperationCanceledException) { cancelledOk=true; }
            Require(cancelledOk,"cancellation");
            var sample=new LogRow(new EventEnvelope(1,source,first),new byte[1024],new byte[32],1);
            var unique=MySqlBatchWriter.UniqueRows(new[]{sample,sample with {EndOffset=2}});
            Require(unique.Length==1,"batch duplicate identical EventId collapsed");
            bool conflict=false;
            try {MySqlBatchWriter.UniqueRows(new[]{sample,sample with {Hash=Enumerable.Repeat((byte)1,32).ToArray()}});}
            catch(InvalidDataException){conflict=true;}
            Require(conflict,"batch duplicate changed hash rejected");
            var chunks=MySqlBatchWriter.Chunks(Enumerable.Repeat(sample,300)).ToArray();
            Require(chunks.Sum(x=>x.Length)==300&&chunks.All(x=>x.Length<=MySqlBatchWriter.MaxRows),"batch statement row cap");
            var large=sample with {Payload=new byte[MySqlBatchWriter.ApproximateByteBudget]};
            Require(MySqlBatchWriter.Chunks(new[]{sample,large,sample}).Select(x=>x.Length).SequenceEqual(new[]{1,1,1}),"oversized singleton isolation");
            await EconomySelfTest.RunAsync(root);
            OutboxRelay.FileSelfTest(root);
            return 0;
        }
        catch(Exception ex) { Console.Error.WriteLine("FAIL self-test: "+ex); return 1; }
        finally { Directory.Delete(root,true); }
    }
}
