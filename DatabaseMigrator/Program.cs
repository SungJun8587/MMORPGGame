using System.Diagnostics;
internal static class Program
{
    private static void PrintHelp()
    {
        Console.WriteLine("DatabaseMigrator DBM06\nCommands: init, migrate, validate, plan, status, history, audit, copy-accounts, backup, backup-history, verify-backup, restore, provision-producers, verify-producers");
        Console.WriteLine("Usage: DatabaseMigrator <command> --config <directory> --migration-root <directory>");
        Console.WriteLine("Legacy: --mode Plan|Initialize|Update|Validate|Audit|CopyAccounts");
        Console.WriteLine("Writes require --server-root <GameServer> --apply --offline. Stop all writers first.");
        Console.WriteLine("Options: --user-host <host>, --existing-users, --resume-completed (init), --source <id> (audit/copy-accounts).");
        Console.WriteLine("Producer commands: --group <id>; provision-producers defaults to offline plan, add --apply --offline to register.");
        Console.WriteLine("LogDB: --provision-logdb, --validate-logdb, --create-logdb, --maintain-logdb, --prepare-numeric-logdb, --extend-numeric-logdb, --check-numeric-logdb, --plan-numeric-coverage, --ensure-numeric-coverage, --inspect-numeric-logdb. Append --server-root <GameServer>.");
        Console.WriteLine("LogDB operations: --logdb-status-all | --logdb-status <group> | --logdb-history <group> | --logdb-check-users <group> | --logdb-backup/restore <group> <path> --apply --offline | --logdb-backup-history/verify-backup <group> <path> | --logdb-create-user <group> writer|reader <host> --apply --offline. Append --server-root <GameServer>.");
        Console.WriteLine("All DB: --all-db plan|create|update|validate|status|backup|drop|reset|legacy|history --server-root <GameServer> --migration-root <DatabaseMigrator> [--apply --offline]");
        Console.WriteLine("plan: no network; status/history: read-only validated migration history. All configured stores are included.");
    }
    private static async Task<int> Main(string[] args)
    {
        if(args.Length>0 && args[0]=="--all-db")return await LogDbOperations.AllAsync(args);
        if(LogDbCommands.Recognized(args))return await LogDbCommands.RunAsync(args);
        string mode="Plan",host="localhost";string? config=null,persistence=null,serverRoot=null,source=null;bool apply=false,offline=false,existing=false,resumeCompleted=false;
        string? backupRoot=null, backupDir=null, storeRef=null; int? groupId=null;
        string stage="arguments";
        try
        {
            if(args.Length==0 || (args.Length==1 && args[0] is "help" or "--help" or "-h")) { PrintHelp(); return 0; }
            if(args.Length==1 && args[0]=="--version") { Console.WriteLine("DatabaseMigrator DBM06"); return 0; }
            int start=0;
            if(!args[0].StartsWith("-",StringComparison.Ordinal))
            {
                mode=args[0] switch { "provision-producers"=>"ProvisionProducers", "verify-producers"=>"VerifyProducers", "backup"=>"Backup", "backup-history"=>"BackupHistory", "verify-backup"=>"VerifyBackup", "restore"=>"Restore", "init"=>"Initialize", "migrate"=>"Update", "validate"=>"Validate", "plan"=>"Plan", "status"=>"Status", "history"=>"History", "audit"=>"Audit", "copy-accounts"=>"CopyAccounts", _=>throw new ArgumentException() };
                start=1;
            }
            var seen=new HashSet<string>(StringComparer.Ordinal);
            for(int i=start;i<args.Length;i++)
            {
                string option=args[i];
                if(!seen.Add(option=="--persistence"?"--migration-root":option) || (start==1 && option=="--mode"))throw new ArgumentException();
                switch(option)
            {
                case "--mode":mode=args[++i];break;
                case "--config":config=args[++i];break;
                case "--persistence": // legacy option name, now points to DatabaseMigrator root
                case "--migration-root":persistence=args[++i];break;
                case "--server-root":serverRoot=args[++i];break;
                case "--user-host":host=args[++i];break;
                case "--source":source=Plan.Id(args[++i]);break;
                case "--backup-root":backupRoot=args[++i];break;
                case "--backup-dir":backupDir=args[++i];break;
                case "--store":storeRef=Plan.Id(args[++i]);break;
                case "--group":if(!int.TryParse(args[++i],out int g)||g<=0)throw new ArgumentException(); groupId=g;break;
                case "--apply":apply=true;break;
                case "--offline":offline=true;break;
                case "--existing-users":existing=true;break;
                case "--resume-completed":resumeCompleted=true;break;
                default:throw new ArgumentException();
                }
            }
            if(mode is not ("Plan" or "Initialize" or "Update" or "Validate" or "Audit" or "CopyAccounts" or "Status" or "History" or "Backup" or "BackupHistory" or "VerifyBackup" or "Restore" or "ProvisionProducers" or "VerifyProducers"))throw new ArgumentException();
            if(!Provisioner.ValidHost(host)||config==null||persistence==null)throw new ArgumentException();
            bool producerMode=mode is "ProvisionProducers" or "VerifyProducers";
            if(producerMode != groupId.HasValue || (producerMode && (existing||resumeCompleted||backupRoot!=null||backupDir!=null||storeRef!=null||source!=null||seen.Contains("--user-host"))))
                throw new ProvisioningDiagnosticException("PRODUCER-ARGS","Specify exactly one --group; unrelated options are not accepted.");
            bool write=(mode is "Initialize" or "Update" or "CopyAccounts" or "Restore" or "Backup") || (mode=="ProvisionProducers" && apply);
            if(!write && (apply||offline))throw new ProvisioningDiagnosticException("CLI-READONLY","Read-only commands do not accept --apply or --offline.");
            if(write && (!apply||!offline))throw new ProvisioningDiagnosticException("CLI-OFFLINE","Write requires --apply and --offline.");
            if(source!=null && mode is not ("Audit" or "CopyAccounts"))throw new ArgumentException();
            if(mode=="CopyAccounts" && source==null)throw new ArgumentException();
            if(resumeCompleted && (mode!="Initialize"||!apply||!offline))throw new ProvisioningDiagnosticException("CFG-RESUME-ARGS","ResumeCompleted requires Initialize, Apply and Offline.");
            if(backupDir!=null && mode is not ("Restore" or "VerifyBackup"))throw new ArgumentException();
            if(storeRef!=null && mode is not ("Backup" or "Restore"))throw new ArgumentException();
            if(mode=="Restore" && (storeRef==null||backupDir==null))throw new ArgumentException();
            backupRoot=Path.GetFullPath(backupRoot??Path.Combine(persistence,"Backups"));
            if(mode=="BackupHistory"){BackupManager.History(backupRoot);return 0;}
            if(mode=="VerifyBackup"){BackupManager.Verify(backupDir??throw new ArgumentException());return 0;}
            stage="offline configuration and migrations";
            var plan=new Plan(Path.GetFullPath(config),Path.GetFullPath(persistence));
            foreach(var s in plan.Stores)Console.WriteLine($"{s.Ref} | {s.Host}:{s.Port}/{s.Database} | {s.User} | migrations={plan.For(s).Length}");
            ProducerTarget? producerTarget=null;
            if(producerMode)
            {
                plan.RequireCleanupScope(Path.GetFullPath(config));
                producerTarget=ProducerTarget.Load(plan,Path.GetFullPath(config),groupId!.Value);
                producerTarget.Print();
                if(mode=="ProvisionProducers" && !apply)
                {
                    Console.WriteLine("PLAN ONLY: no network or changes. Includes disabled channels; initial registration only.");
                    return 0;
                }
            }
            if(mode=="Plan"){Console.WriteLine("PLAN ONLY: no network or changes.");return 0;}
            // Serialize offline write modes with the local topology supervisor (CFG24).
            // Validate/Plan remain read-only and may be invoked while the supervisor holds the lock.
            if(write && string.IsNullOrWhiteSpace(serverRoot))throw new ProvisioningDiagnosticException("CFG-SERVER-ROOT","Write requires --server-root pointing to GameServer.");
            string gameServer=Path.GetFullPath(serverRoot ?? Path.Combine(persistence,"..","GameServer"));
            if(write && (!Directory.Exists(Path.Combine(gameServer,"GatewayServer")) || !Directory.Exists(Path.Combine(gameServer,"ZoneServer"))))throw new ProvisioningDiagnosticException("CFG-SERVER-ROOT","Invalid GameServer source root.");
            string runtime=Path.Combine(gameServer,"Runtime","TopologyStack");
            if(write && (!apply || !offline))throw new InvalidOperationException("Write requires --apply and --offline");
            if(mode is "Initialize" or "Update")plan.RequireCleanupScope(Path.GetFullPath(config));
            if(write)Directory.CreateDirectory(runtime);
            using var offlineLock=write?File.Open(Path.Combine(runtime,"supervisor.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None):null;
            if(write)
            {
                // Marker and process observation only; operator must stop all writers externally.
                if(File.Exists(Path.Combine(gameServer,"Runtime","TopologyStack","active.json")))throw new InvalidOperationException("Topology marker present; offline review required");
                foreach(string name in new[]{"Game.AccountServer","Game.GatewayServer","Game.ZoneServer"})
                {
                    var processes=Process.GetProcessesByName(name);
                    try{if(processes.Length!=0)throw new InvalidOperationException("Game writer process present");}finally{foreach(var p in processes)p.Dispose();}
                }
            }
            using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(30));
            var tool=new Provisioner(plan,host,existing,timeout.Token);
            stage=mode;
            switch(mode)
            {
                case "ProvisionProducers":await tool.ProvisionProducersAsync(producerTarget!,true);break;
                case "VerifyProducers":await tool.ProvisionProducersAsync(producerTarget!,false);break;
                case "Initialize":await tool.InitializeAsync(resumeCompleted);break;
                case "Update":await tool.UpdateAsync(backupRoot);break;
                case "Backup":
                    foreach(var s in storeRef==null?plan.Stores:new[]{BackupManager.Select(plan,storeRef)})await BackupManager.Create(s,backupRoot,timeout.Token);
                    break;
                case "Restore":await BackupManager.Restore(BackupManager.Select(plan,storeRef!),backupDir!,timeout.Token);break;
                case "Validate":await tool.ValidateAsync();break;
                case "Status":await tool.ReportAsync(false);break;
                case "History":await tool.ReportAsync(true);break;
                case "Audit":await tool.AuditAsync(source);break;
                case "CopyAccounts":await tool.CopyAccountsAsync(source??throw new ArgumentException());break;
            }
            Console.WriteLine("Completed requested database operation. Not a production topology approval.");
            return 0;
        }
        catch(Exception ex)
        {
            // Exception message from MySQL can include statements or account data.
            Console.Error.WriteLine("Stopped: "+ex.GetType().Name+(ex is MySqlConnector.MySqlException m?$" (MySQL {m.Number})":""));
            Console.Error.WriteLine("Stage: "+stage);
            if(ex is ProvisioningDiagnosticException diagnostic)
                Console.Error.WriteLine("["+diagnostic.Code+"] "+diagnostic.Message);
            else if(ex is MySqlConnector.MySqlException sql)
                Console.Error.WriteLine(sql.Number switch
                {
                    1044 or 1142 => "[DB-PERMISSION] Check application account grants.",
                    1045 => "[DB-LOGIN] Check application account, password environment variable and MySQL user host.",
                    1049 => "[DB-MISSING] Database does not exist; verify target and initialization plan.",
                    1146 => "[DB-TABLE] Expected table missing; inspect managed state and migration history.",
                    _ => "[DB-CONNECTION/QUERY] Check preceding store/stage and MySQL error number."
                });
            Console.Error.WriteLine("Check configuration, privileges, existing database and migration state. No automatic retry/cleanup.");
            return 1;
        }
    }
}
