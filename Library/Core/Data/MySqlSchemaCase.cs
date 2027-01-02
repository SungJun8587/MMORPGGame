using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using MySqlConnector;
#if SCHEMA_CASE_LINKED
namespace Game.SchemaCompatibility;

#else
namespace Core.Data;
#endif
public static class MySqlSchemaCase
{
    public static bool Matches(string? actual,string? expected,int mode) => mode switch
    {
        0 => actual != null && expected != null && string.Equals(actual,expected,StringComparison.Ordinal),
        1 or 2 => actual != null && expected != null && string.Equals(actual,expected,StringComparison.OrdinalIgnoreCase),
        _ => throw new InvalidDataException("Unsupported lower_case_table_names mode.")
    };
    public static async Task<int> ModeAsync(MySqlConnection db,CancellationToken ct)
    {
        using var cmd=new MySqlCommand("SELECT @@lower_case_table_names",db);
        int mode=Convert.ToInt32(await cmd.ExecuteScalarAsync(ct));
        if(mode is <0 or >2)throw new InvalidDataException("Unsupported lower_case_table_names mode.");
        return mode;
    }
    public static async Task<string> SelectedAsync(MySqlConnection db,string expected,CancellationToken ct)
    {
        int mode=await ModeAsync(db,ct);
        using var cmd=new MySqlCommand("SELECT DATABASE()",db);
        string? actual=await cmd.ExecuteScalarAsync(ct) as string;
        if(!Matches(actual,expected,mode))throw new InvalidDataException("Selected database mismatch.");
        return mode==0?actual!:actual!.ToLowerInvariant();
    }
}
