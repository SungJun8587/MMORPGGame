using System.Diagnostics;
internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        string mode="Plan",host="localhost";string? config=null,persistence=null,source=null;bool apply=false,offline=false,existing=false,resumeCompleted=false;
        string stage="arguments";
        try
        {
            for(int i=0;i<args.Length;i++)switch(args[i])
            {
                case "--mode":mode=args[++i];break;
                case "--config":config=args[++i];break;
                case "--persistence":persistence=args[++i];break;
                case "--user-host":host=args[++i];break;
                case "--source":source=Plan.Id(args[++i]);break;
                case "--apply":apply=true;break;
                case "--offline":offline=true;break;
                case "--existing-users":existing=true;break;
                case "--resume-completed":resumeCompleted=true;break;
                default:throw new ArgumentException();
            }
            if(mode is not ("Plan" or "Initialize" or "Update" or "Validate" or "Audit" or "CopyAccounts"))throw new ArgumentException();
            if(!Provisioner.ValidHost(host)||config==null||persistence==null)throw new ArgumentException();
            if(resumeCompleted && (mode!="Initialize"||!apply||!offline))throw new ProvisioningDiagnosticException("CFG-RESUME-ARGS","ResumeCompleted requires Initialize, Apply and Offline.");
            stage="offline configuration and migrations";
            var plan=new Plan(Path.GetFullPath(config),Path.GetFullPath(persistence));
            foreach(var s in plan.Stores)Console.WriteLine($"{s.Ref} | {s.Host}:{s.Port}/{s.Database} | {s.User} | migrations={plan.For(s).Length}");
            bool write=mode is "Initialize" or "Update" or "CopyAccounts";
            if(mode=="Plan"){Console.WriteLine("PLAN ONLY: no network or changes.");return 0;}
            // Serialize offline write modes with the local topology supervisor (CFG24).
            // Validate/Plan remain read-only and may be invoked while the supervisor holds the lock.
            string gameServer=Path.GetDirectoryName(Path.GetFullPath(persistence))!;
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
                case "Initialize":await tool.InitializeAsync(resumeCompleted);break;
                case "Update":await tool.UpdateAsync();break;
                case "Validate":await tool.ValidateAsync();break;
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
