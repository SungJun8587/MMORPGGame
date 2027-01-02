using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Core.EventLog;

public sealed record LogRetentionRule
{
    public int GoldDays { get; init; }=90;
    public int OtherMonths { get; init; }=12;
    public int AuditFileDays { get; init; }=30;
    public void Validate()
    {
        if(GoldDays is <1 or >1825||OtherMonths is <1 or >60||AuditFileDays is <1 or >1825)
            throw new InvalidDataException("Retention range invalid.");
    }
    // UTC today/current month are never eligible; keep N previous whole periods.
    public DateOnly GoldCutoff(DateOnly today)=>today.AddDays(-GoldDays);
    public DateOnly OtherCutoff(DateOnly today)=>new DateOnly(today.Year,today.Month,1).AddMonths(-OtherMonths);
    public DateOnly FileCutoff(DateOnly today)=>today.AddDays(-AuditFileDays);
}

public sealed record LogRetentionOverride
{
    public int? GoldDays { get; init; }
    public int? OtherMonths { get; init; }
    public int? AuditFileDays { get; init; }
    public LogRetentionRule Apply(LogRetentionRule baseline)=>new()
    {
        GoldDays=GoldDays??baseline.GoldDays,
        OtherMonths=OtherMonths??baseline.OtherMonths,
        AuditFileDays=AuditFileDays??baseline.AuditFileDays
    };
}

public sealed record LogRetentionPolicy
{
    public int Version { get; init; }=1;
    public bool Enabled { get; init; }
    public bool AllowFileQuarantine { get; init; }
    public LogRetentionRule Defaults { get; init; }=new();
    public Dictionary<string,LogRetentionOverride> Groups { get; init; }=new(StringComparer.Ordinal);

    public LogRetentionRule ForGroup(int group)
    {
        if(group<0)throw new ArgumentException("Invalid group.");
        return Groups.TryGetValue(group.ToString(CultureInfo.InvariantCulture),out var rule)?rule.Apply(Defaults):Defaults;
    }
    public static LogRetentionPolicy Load(string path)
    {
        using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        if(stream.Length>256*1024)throw new InvalidDataException("Retention policy too large.");
        byte[] bytes=new byte[(int)stream.Length];stream.ReadExactly(bytes);
        if(stream.ReadByte()!=-1)throw new InvalidDataException("Retention policy changed.");
        return Parse(bytes);
    }
    public static LogRetentionPolicy Parse(ReadOnlyMemory<byte> bytes)
    {
        if(bytes.Length>256*1024)throw new InvalidDataException("Retention policy too large.");
        if(bytes.Span.StartsWith(new byte[]{0xEF,0xBB,0xBF}))bytes=bytes[3..];
        using var doc=JsonDocument.Parse(bytes);
        CheckUnique(doc.RootElement);
        var p=doc.RootElement.Deserialize<LogRetentionPolicy>(new JsonSerializerOptions{UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow})
            ??throw new InvalidDataException("Invalid policy.");
        if(p.Version!=1||p.Defaults is null||p.Groups is null||p.Groups.Count>1024||p.AllowFileQuarantine&&!p.Enabled)
            throw new InvalidDataException("Invalid retention policy.");
        p.Defaults.Validate();
        foreach(var (key,value) in p.Groups)
        {
            if(!int.TryParse(key,NumberStyles.None,CultureInfo.InvariantCulture,out int group)||group<0||
                group.ToString(CultureInfo.InvariantCulture)!=key||value is null)
                throw new InvalidDataException("Invalid retention group.");
            value.Apply(p.Defaults).Validate();
        }
        return p;
    }
    private static void CheckUnique(JsonElement e)
    {
        if(e.ValueKind==JsonValueKind.Object)
        {
            var seen=new HashSet<string>(StringComparer.Ordinal);
            foreach(var prop in e.EnumerateObject()){if(!seen.Add(prop.Name))throw new InvalidDataException("Duplicate retention key.");CheckUnique(prop.Value);}
        }
        else if(e.ValueKind==JsonValueKind.Array)foreach(var x in e.EnumerateArray())CheckUnique(x);
    }
}
