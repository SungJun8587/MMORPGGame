using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Collections.Generic;
using ClosedXML.Excel;
namespace Game.Tool;
internal static class WorldWorkbookSync
{
    public static void Write(string source, string output)
    {
        using var book = new XLWorkbook(Path.Combine(source,"World.xlsx"));
        foreach(string name in new[]{"Npc","Spawn","Block"})
        {
            using var doc=JsonDocument.Parse(File.ReadAllText(Path.Combine(output,name+".json")));
            var rows=doc.RootElement.GetProperty(name).EnumerateArray().ToArray();
            var sheet=book.Worksheet(name);
            int cols=sheet.Row(1).LastCellUsed()?.Address.ColumnNumber ?? throw new InvalidDataException(name+": header missing");
            var keys=Enumerable.Range(1,cols).Select(c=>sheet.Cell(1,c).GetString().Split(':')[0].Trim()).ToArray();
            if(keys.Any(string.IsNullOrWhiteSpace)||keys.Distinct().Count()!=cols||!keys.Contains("ZoneId")) throw new InvalidDataException(name+": invalid headers");
            foreach(var row in rows)
            {
                if(row.GetProperty("ZoneId").GetInt32()!=1) throw new InvalidDataException(name+": only Zone1 is supported");
                foreach(var prop in row.EnumerateObject()) if(!keys.Contains(prop.Name)) throw new InvalidDataException(name+": unknown field "+prop.Name);
            }
            int last=sheet.LastRowUsed()?.RowNumber()??1;
            if(last>1) sheet.Range(2,1,last,cols).Clear(XLClearOptions.Contents);
            for(int i=0;i<rows.Length;i++) for(int c=0;c<cols;c++)
            {
                if(!rows[i].TryGetProperty(keys[c],out var v)||v.ValueKind==JsonValueKind.Null) continue;
                var cell=sheet.Cell(i+2,c+1);
                switch(v.ValueKind)
                {
                    case JsonValueKind.String: cell.Value=v.GetString()!; break;
                    case JsonValueKind.Number: cell.Value=v.GetDouble(); break;
                    case JsonValueKind.True: cell.Value=true; break;
                    case JsonValueKind.False: cell.Value=false; break;
                    default: throw new InvalidDataException(name+": unsupported field "+keys[c]);
                }
            }
        }
        string path=Path.Combine(output,"World.xlsx");
        if(File.Exists(path)) throw new IOException("Output workbook already exists");
        book.SaveAs(path);
    }
}
