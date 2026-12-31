using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Game.ZoneCommon;

internal sealed record Check(string Stage,string Scope,string Name,string Status,string Detail);
internal sealed class Report
{
    internal readonly List<Check> Checks=new();
    internal void Add(string stage,string scope,string name,bool ok,string detail="")=>Checks.Add(new(stage,scope,name,ok?"pass":"fail",detail));
    internal void Info(string stage,string scope,string name,string detail)=>Checks.Add(new(stage,scope,name,"info",detail));
    internal int Print(string? fingerprint)
    {
        Console.WriteLine(JsonSerializer.Serialize(new {
            schemaVersion=1, generatedUtc=DateTimeOffset.UtcNow, fingerprint,
            checks=Checks, checksPassed=Checks.Count(c=>c.Status=="pass"),
            checksFailed=Checks.Count(c=>c.Status=="fail"), productionReady=false,
            liveChannelTransfer=false, scopedReplayEnabled=false,
            limitation="Observations are not an authorization or an atomic cross-store snapshot."
        },new JsonSerializerOptions{WriteIndented=true,PropertyNamingPolicy=JsonNamingPolicy.CamelCase}));
        return Checks.Any(c=>c.Status=="fail")?1:0;
    }
}
internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        var report=new Report(); string? fingerprint=null;
        try
        {
            if(args.SequenceEqual(new[]{"--self-test"})) { SelfTests.Run(report); return report.Print(null); }
            string? config=null; bool all=false,pubsub=false; int samples=3; HandoffRequest? handoff=null;
            for(int i=0;i<args.Length;i++)
            {
                switch(args[i])
                {
                    case "--config" when config==null: config=args[++i]; break;
                    case "--all" when !all: all=true; break;
                    case "--pubsub" when !pubsub: pubsub=true; break;
                    case "--samples": samples=int.Parse(args[++i]); if(samples<1||samples>20) throw new ArgumentException(); break;
                    case "--handoff" when handoff==null:
                        handoff=new(int.Parse(args[++i]),int.Parse(args[++i]),int.Parse(args[++i]),ulong.Parse(args[++i]),ulong.Parse(args[++i]),Guid.ParseExact(args[++i],"N"));
                        break;
                    default: throw new ArgumentException();
                }
            }
            var cfg=new TopologyConfig(config??throw new ArgumentException());
            fingerprint=cfg.Fingerprint;
            if(handoff!=null && !cfg.Groups.Any(g=>g.Id==handoff.Group && (all||g.Enabled))) throw new ArgumentException();
            report.Add("CFG13","topology","reference structure",true);
            using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(3));
            var probe=new Probes(cfg,report,samples,pubsub,timeout.Token);
            await probe.RunAsync(all,handoff);
            RecoveryInventory.Run(cfg,report);
            report.Info("HF5","topology","external writer fence","UNVERIFIED: Redis key absence and SQL inventory are observations only; startup guard release is not authorized.");
            var active=cfg.Groups.SelectMany(g=>g.Channels).Where(c=>c.Active).ToArray();
            report.Add("CFG16","topology","current runtime limit",active.Length==1 && active[0].Group==1 && active[0].Id==1,
                $"active channels={active.Length}; current launcher remains group 1/channel 1 only");
            report.Info("CFG16","topology","production activation","BLOCKED: no scoped replay or verified live ownership transfer; group routing remains single-active");
            report.Add("CFG18","topology","config unchanged during observation",TopologyConfig.Hash(cfg.ConfigDir)==fingerprint);
            return report.Print(fingerprint);
        }
        catch(Exception ex)
        {
            // No exception message/connection string or raw user inputs in output.
            report.Add("CFG18","execution","unable to complete",false,ex.GetType().Name);
            report.Print(fingerprint); return 2;
        }
    }
}
