using Game.LogServer;

if (args.Length == 1 && args[0] == "--self-test")
    return await CollectorSelfTest.RunAsync();
if(args.Length>=1&&args[0] is "--plan-log-retention" or "--archive-logdb-partition" or "--archive-audit-file" or "--verify-log-archive" or "--quarantine-audit-file" or "--restore-audit-file")
{
    string mode=args[0];
    bool valid=mode switch
    {
        "--plan-log-retention"=>args.Length==3,
        "--archive-logdb-partition"=>args.Length==7&&args[6]=="--offline",
        "--archive-audit-file"=>args.Length==6&&args[5]=="--offline",
        "--verify-log-archive"=>args.Length==2,
        "--quarantine-audit-file"=>args.Length==7&&args[5]=="--apply"&&args[6]=="--offline",
        "--restore-audit-file"=>args.Length==5&&args[3]=="--apply"&&args[4]=="--offline",
        _=>false
    };
    if(!valid){Console.Error.WriteLine("See EL14_Log_Retention_Archive.md.");return 2;}
    using var archiveStop=new CancellationTokenSource();
    Console.CancelKeyPress+=(_,e)=>{e.Cancel=true;archiveStop.Cancel();};
    try
    {
        var ct=archiveStop.Token;
        if(mode=="--verify-log-archive")
        {
            var verified=await ArchiveSafety.ReadVerifiedAsync(args[1],ct);
            Console.WriteLine($"Archive verified: {verified.Kind}, Group={verified.GroupId}, files={verified.Files.Length}.");
        }
        else
        {
            var opt=CollectorOptions.Load(args[1]);
            if(mode=="--restore-audit-file")await AuditFileArchive.RestoreAsync(opt,args[2],ct);
            else
            {
                var policy=Core.EventLog.LogRetentionPolicy.Load(args[2]);
                if(mode=="--plan-log-retention")await LogDbArchive.PlanAsync(opt,policy,ct);
                else if(mode=="--archive-logdb-partition")await LogDbArchive.ArchiveAsync(opt,policy,args[3],args[4],args[5],ct);
                else if(mode=="--archive-audit-file")await AuditFileArchive.ArchiveAsync(opt,policy,args[3],args[4],ct);
                else await AuditFileArchive.QuarantineAsync(opt,policy,args[3],args[4],ct);
            }
        }
        return 0;
    }
    catch(OperationCanceledException)when(archiveStop.IsCancellationRequested){Console.Error.WriteLine("Archive operation cancelled. Inspect incomplete output before retry.");return 1;}
    catch(Exception ex){Console.Error.WriteLine($"Archive operation stopped: {ex.GetType().Name}. Inspect source/manifest/quarantine before retry.");return 1;}
}
if (args.Length>=1&&args[0] is "--provision-logdb" or "--maintain-logdb" or "--prepare-numeric-logdb" or "--extend-numeric-logdb" or "--check-numeric-logdb" or "--plan-numeric-coverage" or "--ensure-numeric-coverage" or "--inspect-numeric-logdb")
{
    Console.Error.WriteLine("LogDB schema operations moved to DatabaseMigrator. Use the same operation with --server-root <GameServer>.");
    return 2;
}
if (args.Length >= 2 && args[0] == "--relay")
{
    if (args.Length > 3 || (args.Length == 3 && args[2] is not ("--once" or "--replay" or "--check"))) return 2;
    using var relayStop = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; relayStop.Cancel(); };
    try
    {
        var relayOptions = RelayOptions.Load(args[1]);
        string relayConnection = Environment.GetEnvironmentVariable(relayOptions.ConnectionStringEnvironment)
            ?? throw new InvalidDataException("Relay connection environment variable missing.");
        if (args.Length == 3 && args[2] == "--check")
        {
            await new OutboxRelay(relayOptions,relayConnection).VerifyAsync(relayStop.Token);
            Console.WriteLine("Relay DB scope/schema query OK (read-only).");
            return 0;
        }
        var watcher = StopMarker.WatchAsync(relayOptions.StopFile,relayStop);
        try { await new OutboxRelay(relayOptions,relayConnection).RunAsync(args.Length==3,args.Length==3 && args[2]=="--replay",relayStop.Token); }
        finally { relayStop.Cancel(); await watcher; }
        return 0;
    }
    catch (OperationCanceledException) when (relayStop.IsCancellationRequested) { return 0; }
    catch (Exception ex) { Console.Error.WriteLine($"Outbox relay failed: {ex.GetType().Name}"); return 1; }
}
if (args.Length is < 2 or > 3 || args[0] != "--config" || (args.Length == 3 && args[2] is not ("--once" or "--check")))
{
    Console.Error.WriteLine("Usage: Game.LogServer --config <json> [--once|--check] | --relay <json> [--once|--replay|--check] | --self-test");
    return 2;
}
using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
Task? markerWatcher = null;
CollectorHealth? health=null;
bool failed=false;
try
{
    var options = CollectorOptions.Load(args[1]);
    bool checkOnly=args.Length==3&&args[2]=="--check";
    if(!checkOnly)health=CollectorHealth.TryCreate(options,Console.WriteLine);
    
    string connection = Environment.GetEnvironmentVariable(options.ConnectionStringEnvironment)
        ?? throw new InvalidDataException("LogDB connection environment variable missing.");
    if (string.IsNullOrWhiteSpace(connection)) throw new InvalidDataException("Empty LogDB connection.");
    var builder = new MySqlConnector.MySqlConnectionStringBuilder(connection);
    if (options.ExpectedDatabase != null && builder.Database != options.ExpectedDatabase) throw new InvalidDataException("LogDB database name mismatch.");
    if (string.IsNullOrWhiteSpace(builder.Database)) throw new InvalidDataException("A dedicated database is required.");
    builder.ConnectionTimeout = 10;
    builder.DefaultCommandTimeout = 30;
    var store = new MySqlLogStore(options, builder.ConnectionString, Console.WriteLine);
    var collector = new FileCollector(options, store, message => Console.WriteLine($"[{DateTimeOffset.UtcNow:O}] {message}"),(lines,bytes)=>health?.RecordCommit(lines,bytes));
    // Read-only check does not watch or create stop markers or ingest files.
    if (args.Length == 3 && args[2] == "--check")
    {
        await store.VerifyTablesAsync(stop.Token);
        Console.WriteLine("Collector DB scope/schema query OK (read-only).");
        return 0;
    }
    markerWatcher = StopMarker.WatchAsync(options.StopFile,stop);
    // Fail closed at startup on configuration/schema errors.
    await store.VerifyScopeAsync(stop.Token);
    Console.WriteLine($"LogServer started: {options.ScopeFolder}");
    do
    {
        int failures;
        health?.BeginScan();
        try { failures = await collector.ScanAsync(stop.Token); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { throw; }
        catch (Exception ex) { Console.Error.WriteLine($"Scan failed: {ex.GetType().Name}"); failures = 1; }
        health?.CompleteScan(failures);
        if (args.Length == 3) {failed=failures!=0;return failed?1:0;}
        await Task.Delay(options.PollIntervalMs, stop.Token);
    } while (!stop.IsCancellationRequested);
    return 0;
}
catch (OperationCanceledException) when (stop.IsCancellationRequested) { return 0; }
catch (Exception ex) { failed=true;Console.Error.WriteLine($"LogServer startup failed: {ex.GetType().Name}"); return 1; }

finally
{
    stop.Cancel();
    try { if (markerWatcher != null) await markerWatcher; }
    finally { if(health!=null)try{await health.FinishAsync(failed);}catch{} }
}
