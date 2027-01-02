using System.Globalization;

namespace Game.LogServer;

// UTC calendar only. Direct user-provided identifiers never enter SQL.
internal static class LogDbPartitionPlan
{
    internal sealed record Detail(string Table,string Category,bool Daily)
    {
        public string Shadow=>Table+"_el14_part";
        public string Backup=>Table+"_el14_plain";
    }
    internal sealed record Boundary(string Name,DateOnly? LessThan)
    {
        public string Sql=>$"PARTITION `{Name}` VALUES LESS THAN ({(LessThan.HasValue ? "'"+LessThan.Value.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture)+"'" : "MAXVALUE")})";
    }
    internal static readonly Detail[] Tables=[
        new("gold_logs","Gold",true),new("red_diamond_logs","RedDiamond",false),new("blue_diamond_logs","BlueDiamond",false),
        new("equipment_logs","Equipment",false),new("equipment_enhance_logs","EquipmentEnhance",false),
        new("equipment_upgrade_logs","EquipmentUpgrade",false),new("equipment_option_logs","EquipmentOption",false),
        new("equipment_socket_logs","EquipmentSocket",false),new("equipment_state_logs","EquipmentState",false),
        new("item_logs","Item",false)];
    internal static IEnumerable<string> AuxiliaryTables=>Tables.SelectMany(t=>new[]{t.Shadow,t.Backup});
    internal static DateOnly Parse(string s)=>DateOnly.ParseExact(s,"yyyy-MM-dd",CultureInfo.InvariantCulture);
    internal static void Validate(DateOnly start,DateOnly end)
    {
        if(start.Year<1001||end.Year>9998||start>=end||end.DayNumber-start.DayNumber>400)
            throw new ArgumentException("Partition window must be 1..400 UTC days.");
    }
    internal static Boundary[] Boundaries(Detail t,DateOnly start,DateOnly end)
    {
        if(start.Year<1001||end.Year>9998||start>=end||end.DayNumber-start.DayNumber>2000)
            throw new ArgumentException("Partition history exceeds 2000 UTC days; archive design required.");
        if(!t.Daily)
        {
            start=new DateOnly(start.Year,start.Month,1);
            if(end.Day!=1)end=new DateOnly(end.Year,end.Month,1).AddMonths(1);
        }
        var result=new List<Boundary>{new("p_before",start)};
        for(var d=start;d<end;)
        {
            var next=t.Daily?d.AddDays(1):d.AddMonths(1);
            result.Add(new("p"+d.ToString(t.Daily?"yyyyMMdd":"yyyyMM",CultureInfo.InvariantCulture),next));d=next;
        }
        result.Add(new("p_future",null));
        return result.ToArray();
    }
    internal static string CreateShadow(Detail t)=>$"CREATE TABLE `{t.Shadow}` LIKE `{t.Table}`";
    internal static string ChangeShadowKeys(Detail t,bool addIndex)=>
        $"ALTER TABLE `{t.Shadow}` DROP PRIMARY KEY, ADD PRIMARY KEY (event_id,occurred_utc)"+
        (addIndex?", ADD INDEX ix_el14_group_time (group_id,occurred_utc,event_id)":"");
    internal static string PartitionShadow(Detail t,DateOnly start,DateOnly end)=>
        $"ALTER TABLE `{t.Shadow}` PARTITION BY RANGE COLUMNS (occurred_utc) ("+
        string.Join(", ",Boundaries(t,start,end).Select(x=>x.Sql))+")";
    // Retain backup tables. No drop/truncate/partition delete operation in this tool.
    internal static string ActivateSql()=>"RENAME TABLE "+string.Join(", ",Tables.SelectMany(t=>new[]{
        $"`{t.Table}` TO `{t.Backup}`",$"`{t.Shadow}` TO `{t.Table}`"}));
    internal static string ExtendSql(Detail t,DateOnly currentEnd,DateOnly requestedEnd)
    {
        if(!t.Daily && currentEnd.Day!=1)throw new ArgumentException("Monthly boundary must start at month boundary.");
        Validate(currentEnd,requestedEnd);
        var next=Boundaries(t,currentEnd,requestedEnd).Skip(1); // Keep existing p_before and history.
        return $"ALTER TABLE `{t.Table}` REORGANIZE PARTITION p_future INTO ("+string.Join(", ",next.Select(x=>x.Sql))+")";
    }
}
