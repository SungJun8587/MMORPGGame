using System.Globalization;

namespace Game.LogServer;

// The policy computes UTC coverage, not retention. Only p_future is reorganized.
internal static class NumericPartitionPolicy
{
    internal sealed record Extension(string Table,DateOnly CurrentEnd,DateOnly TargetEnd,string Sql);
    internal static DateOnly Target(bool daily,DateOnly today,int dailyAhead,int monthlyAhead)
    {
        if(dailyAhead is <1 or >90||monthlyAhead is <1 or >12)throw new ArgumentOutOfRangeException("Coverage must be daily 1..90, monthly 1..12.");
        // Include today/current month plus the requested number of future days/months.
        return daily?today.AddDays(dailyAhead+1):new DateOnly(today.Year,today.Month,1).AddMonths(monthlyAhead+1);
    }
    internal static Extension? Plan(LogDbPartitionPlan.Detail table,LogDbPartitionPlan.Boundary[] layout,DateOnly requestedEnd)
    {
        if(layout.Length<3||layout[0].LessThan is not DateOnly start||layout[^2].LessThan is not DateOnly current||
            !layout.SequenceEqual(LogDbPartitionPlan.Boundaries(table,start,current)))
            throw new InvalidDataException("Unexpected numeric partition layout.");
        DateOnly end=table.Daily||requestedEnd.Day==1?requestedEnd:new DateOnly(requestedEnd.Year,requestedEnd.Month,1).AddMonths(1);
        if(end<=current)return null;
        LogDbPartitionPlan.Validate(current,end);
        if(end.DayNumber-start.DayNumber>2000)throw new InvalidDataException("Numeric partition history exceeds supported window.");
        var next=LogDbPartitionPlan.Boundaries(table,current,end).Skip(1);
        string name=table.Table+"_numeric";
        return new(name,current,end,$"ALTER TABLE {name} REORGANIZE PARTITION p_future INTO ("+string.Join(", ",next.Select(x=>x.Sql))+")");
    }
    internal static int ParseCoverage(string value)=>int.Parse(value,NumberStyles.None,CultureInfo.InvariantCulture);
}
