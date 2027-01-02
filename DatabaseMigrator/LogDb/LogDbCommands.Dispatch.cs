using Game.LogServer;
internal static partial class LogDbCommands
{
    private static async Task<int> DispatchAsync(string[] args)
    {
if (args.Length >= 1 && args[0] is "--prepare-numeric-logdb" or "--extend-numeric-logdb" or "--check-numeric-logdb" or "--plan-numeric-coverage" or "--ensure-numeric-coverage" or "--inspect-numeric-logdb")
{
    string mode=args[0];
    bool valid=mode switch
    {
        "--prepare-numeric-logdb"=>args.Length==6&&args[4]=="--apply"&&args[5]=="--offline",
        "--extend-numeric-logdb"=>args.Length==5&&args[3]=="--apply"&&args[4]=="--offline",
        "--plan-numeric-coverage" or "--inspect-numeric-logdb"=>args.Length==4,
        "--ensure-numeric-coverage"=>args.Length==6&&args[4]=="--apply"&&args[5]=="--offline",
        _=>args.Length==3&&args[2]=="--offline"
    };
    if(!valid){Console.Error.WriteLine("See EL14_Numeric_LogId.md.");return 2;}
    using var numericStop=new CancellationTokenSource();
    Console.CancelKeyPress+=(_,e)=>{e.Cancel=true;numericStop.Cancel();};
    try
    {
        var opt=CollectorOptions.Load(args[1]);
        if(mode=="--prepare-numeric-logdb")
            await NumericLogMigration.PrepareAsync(opt,LogDbPartitionPlan.Parse(args[2]),LogDbPartitionPlan.Parse(args[3]),numericStop.Token);
        else if(mode=="--extend-numeric-logdb")
            await NumericLogMigration.ExtendAsync(opt,LogDbPartitionPlan.Parse(args[2]),numericStop.Token);
        else if(mode is "--plan-numeric-coverage" or "--ensure-numeric-coverage")
            await NumericLogMigration.CoverageAsync(opt,NumericPartitionPolicy.ParseCoverage(args[2]),NumericPartitionPolicy.ParseCoverage(args[3]),mode=="--ensure-numeric-coverage",numericStop.Token);
        else if(mode=="--inspect-numeric-logdb")
            await NumericLogMigration.InspectAsync(opt,LogDbPartitionPlan.Parse(args[2]),LogDbPartitionPlan.Parse(args[3]),numericStop.Token);
        else
        {
            await using var db=await LogDbPartitionMaintenance.Open(opt,numericStop.Token,true);
            if(!await NumericLogProjection.IsReadyAsync(db,null,opt.GroupId,numericStop.Token))return 1;
            await NumericLogMigration.VerifyAsync(db,opt,numericStop.Token);
        }
        return 0;
    }
    catch(Exception ex){Console.Error.WriteLine($"Numeric LogDB operation stopped: {ex.GetType().Name}. Inspect schema/backup state.");return 1;}
}
if (args.Length >= 1 && args[0] == "--maintain-logdb")
{
    // Plan has no database connection. All writes are explicit offline DBA operations.
    // indexes: <config> indexes --apply --offline
    // prepare/activate: <config> <mode> <start> <end-exclusive> --apply --offline
    // extend: <config> extend <end-exclusive> --apply --offline
    // plan: <config> plan <start> <end-exclusive>
    if(args.Length<3) return 2;
    string mode=args[2];
    bool valid=mode switch
    {
        "plan"=>args.Length==5,
        "inspect"=>args.Length==3,
        "indexes"=>args.Length==5&&args[3]=="--apply"&&args[4]=="--offline",
        "prepare" or "activate"=>args.Length==7&&args[5]=="--apply"&&args[6]=="--offline",
        "extend"=>args.Length==6&&args[4]=="--apply"&&args[5]=="--offline",
        _=>false
    };
    if(!valid){Console.Error.WriteLine("Invalid maintenance arguments. See EL14_LogDB_Partition_Maintenance.md.");return 2;}
    using var maintenanceStop=new CancellationTokenSource();
    Console.CancelKeyPress+=(_,e)=>{e.Cancel=true;maintenanceStop.Cancel();};
    try
    {
        var opt=CollectorOptions.Load(args[1]);
        DateOnly start=default,end=default;
        if(mode is "plan" or "prepare" or "activate")
        {start=LogDbPartitionPlan.Parse(args[3]);end=LogDbPartitionPlan.Parse(args[4]);}
        if(mode=="extend")
        {end=LogDbPartitionPlan.Parse(args[3]);start=end.AddDays(-1);}
        if(mode=="plan")LogDbPartitionMaintenance.Plan(opt,start,end);
        else if(mode=="inspect")await LogDbPartitionMaintenance.InspectAsync(opt,maintenanceStop.Token);
        else await LogDbPartitionMaintenance.RunAsync(opt,mode,start,end,maintenanceStop.Token);
        return 0;
    }
    catch(Exception ex){Console.Error.WriteLine($"LogDB maintenance stopped: {ex.GetType().Name}. Inspect current schema/backup state before retrying.");return 1;}
}
if (args.Length >= 1 && args[0] == "--provision-logdb")
{
    if (args.Length != 4 || args[2] != "--apply" || args[3] != "--offline")
    {
        Console.Error.WriteLine("Usage: DatabaseMigrator --provision-logdb <config> --apply --offline --server-root <GameServer>");
        return 2;
    }
    using var provisionStop = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; provisionStop.Cancel(); };
    try
    {
        await LogDbProvisioner.RunAsync(CollectorOptions.Load(args[1]), provisionStop.Token);
        return 0;
    }
    catch (Exception ex) { Console.Error.WriteLine($"LogDB initialization failed: {ex.GetType().Name}"); return 1; }
}
        return 2;
    }
}
