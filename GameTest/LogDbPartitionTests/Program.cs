using Game.LogServer;
static void Check(bool ok,string name){if(!ok)throw new InvalidOperationException(name);Console.WriteLine("PASS: "+name);}
var gold=LogDbPartitionPlan.Tables.Single(x=>x.Daily);
var other=LogDbPartitionPlan.Tables.Single(x=>x.Table=="item_logs");
var start=new DateOnly(2028,2,28);var end=new DateOnly(2028,3,2);
var d=LogDbPartitionPlan.Boundaries(gold,start,end);
Check(gold.Table=="gold_logs"&&LogDbPartitionPlan.Tables.Length==10,"ten tables, only gold daily");
Check(d.Select(x=>x.Name).SequenceEqual(new[]{"p_before","p20280228","p20280229","p20280301","p_future"}),"leap day calendar");
Check(d[2].LessThan==new DateOnly(2028,3,1)&&d[^1].LessThan==null,"daily exclusive boundary");
var m=LogDbPartitionPlan.Boundaries(other,start,end);
Check(m.Select(x=>x.Name).SequenceEqual(new[]{"p_before","p202802","p202803","p_future"}),"monthly alignment");
Check(m[0].LessThan==new DateOnly(2028,2,1)&&m[^2].LessThan==new DateOnly(2028,4,1),"month boundary rounding");
Check(LogDbPartitionPlan.ChangeShadowKeys(gold,true).Contains("PRIMARY KEY (event_id,occurred_utc)")&&
    !LogDbPartitionPlan.ChangeShadowKeys(gold,false).Contains("ADD INDEX"),"composite PK and inherited index");
Check(LogDbPartitionPlan.PartitionShadow(gold,start,end).Contains("PARTITION BY RANGE COLUMNS (occurred_utc)"),"partition DDL");
Check(LogDbPartitionPlan.ExtendSql(gold,end,end.AddDays(2)).Contains("p20280302")&&
    !LogDbPartitionPlan.ExtendSql(gold,end,end.AddDays(2)).Contains("p_before"),"future partition reorganization");
Check(LogDbPartitionPlan.ActivateSql().StartsWith("RENAME TABLE")&&
    LogDbPartitionPlan.ActivateSql().Contains("gold_logs_el14_plain")&&!LogDbPartitionPlan.ActivateSql().Contains("log_events"),"single rename preserves backups and registry");
try{LogDbPartitionPlan.Validate(start,start.AddDays(401));throw new InvalidOperationException("expected range rejection");}
catch(ArgumentException){Console.WriteLine("PASS: bounded initial plan");}

var today=new DateOnly(2028,2,28);
Check(NumericPartitionPolicy.Target(true,today,2,3)==new DateOnly(2028,3,2),"numeric daily coverage inclusive today");
Check(NumericPartitionPolicy.Target(false,today,2,3)==new DateOnly(2028,6,1),"numeric monthly coverage inclusive current month");
Check(NumericPartitionPolicy.Plan(gold,d,end)==null,"numeric plan idempotent");
var extension=NumericPartitionPolicy.Plan(gold,d,end.AddDays(2))!;
Check(extension.Table=="gold_logs_numeric"&&extension.CurrentEnd==end&&extension.TargetEnd==end.AddDays(2)&&extension.Sql.Contains("p20280302")&&!extension.Sql.Contains("p_before"),"numeric gold extension");
var monthly=NumericPartitionPolicy.Plan(other,m,new DateOnly(2028,4,15))!;
Check(monthly.TargetEnd==new DateOnly(2028,5,1)&&monthly.Sql.Contains("p202804"),"numeric monthly extension rounds end");
try{NumericPartitionPolicy.Plan(gold,d[..^1],end.AddDays(2));throw new InvalidOperationException("expected invalid layout");}
catch(InvalidDataException){Console.WriteLine("PASS: numeric malformed layout rejected");}
