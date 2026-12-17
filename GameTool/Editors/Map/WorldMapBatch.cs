using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Game.MapCore;

namespace Game.MapEditor;

internal static class WorldMapBatch
{
    internal static int Run(string[] args)
    {
        if(args.Length!=6 || !int.TryParse(args[4],out int size) || !int.TryParse(args[5],out int mask))
        {
            Console.Error.WriteLine("Usage: GameTool --export-worldmap <map.json> <GameData> <output.png> <2048|4096|8192> <layer mask 0..511>");
            return 2;
        }
        try
        {
            if((size!=2048 && size!=4096 && size!=8192)||mask<0||mask>511)throw new ArgumentException("Invalid size or layer mask.");
            string mapPath=Path.GetFullPath(args[1]);
            string data=Path.GetFullPath(args[2]);
            if(!Directory.Exists(data))throw new DirectoryNotFoundException(data);
            string output=Path.GetFullPath(args[3]);
            if(!string.Equals(Path.GetExtension(output),".png",StringComparison.OrdinalIgnoreCase))throw new ArgumentException("Output must be PNG.");
            var map=MapIo.Load(mapPath,out string error);
            if(map==null)throw new InvalidDataException(error);
            Validate(map);
            System.Windows.Forms.Application.EnableVisualStyles();
            using var explorer=new WorldExplorer(map,mapPath,data);
            explorer.ExportPng(output,size,mask);
            Console.WriteLine("Saved: "+output);
            return 0;
        }
        catch(Exception ex){Console.Error.WriteLine(ex);return 1;}
    }

    internal static void Validate(MapFile map)
    {
        long cells = (long)map.Width * map.Height;
        if (map.ZoneId == 0 || map.Width <= 0 || map.Height <= 0 || cells > MapFile.MaxCells ||
            map.Tiles == null || map.Blocked == null || map.Tiles.LongLength != cells || map.Blocked.LongLength != cells ||
            !float.IsFinite(map.TileSize) || map.TileSize <= 0 || !float.IsFinite(map.WorldWidth) || !float.IsFinite(map.WorldHeight) ||
            map.WorldWidth <= 0 || map.WorldHeight <= 0)
            throw new InvalidDataException("Invalid map dimensions or arrays.");
        var ids = new HashSet<int>();
        foreach (var d in map.TileDefs)
            if (d.Id < 0 || d.Id > ushort.MaxValue || !ids.Add(d.Id)) throw new InvalidDataException("Invalid or duplicate tile ID: " + d.Id);
        foreach (var id in map.Tiles)
            if (!ids.Contains(id)) throw new InvalidDataException("Undefined tile ID: " + id);
        foreach (var o in map.Objects)
            if (string.IsNullOrEmpty(o.Template) || !map.Templates.ContainsKey(o.Template) ||
                !float.IsFinite(o.X) || !float.IsFinite(o.Y) || !float.IsFinite(o.Scale) || o.Scale <= 0 || !float.IsFinite(o.Rotation))
                throw new InvalidDataException("Invalid object template or transform.");
    }

    internal static string ReleaseExecutable()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        string exe = Path.Combine(current.FullName, "GameTool.exe");
        if (string.Equals(current.Name, "Release", StringComparison.OrdinalIgnoreCase) && File.Exists(exe)) return exe;
        string release = Path.Combine(current.Parent?.FullName ?? current.FullName, "Release", "GameTool.exe");
        if (File.Exists(release)) return release;
        throw new FileNotFoundException("Build GameTool in Release configuration first.", release);
    }

    // Literal paths: percent escaped, delayed expansion disabled, no CALL.
    static string Quote(string value)
    {
        if(value.Contains('"') || value.Any(char.IsControl)) throw new ArgumentException("Invalid batch path.");
        return "\"" + value.Replace("%", "%%") + "\"";
    }
    internal static void Write(string path,string exe,string map,string data,int size,int mask,string outputName)
        => WriteMany(path,exe,new[]{(map,outputName)},data,size,mask);

    internal static void WriteMany(string path,string exe,IEnumerable<(string Map,string Output)> maps,string data,int size,int mask)
    {
        if ((size != 2048 && size != 4096 && size != 8192) || mask < 0 || mask > 511) throw new ArgumentException("Invalid export settings.");
        if (!File.Exists(exe)) throw new FileNotFoundException("GameTool.exe not found",exe);
        if (!Directory.Exists(data)) throw new DirectoryNotFoundException(data);
        var jobs = maps.ToArray();
        if (jobs.Length == 0) throw new ArgumentException("No maps selected.");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var lines = new List<string>{"@echo off", "setlocal DisableDelayedExpansion", "chcp 65001 >nul", "set \"LOG=%~dp0%~n0.log\"", "echo Export started >\"%LOG%\"", "if errorlevel 1 exit /b 1"};
        foreach (var job in jobs)
        {
            if (!File.Exists(job.Map)) throw new FileNotFoundException("Map not found",job.Map);
            if (!System.Text.RegularExpressions.Regex.IsMatch(job.Output, @"\Azone[0-9]+\.png\z") || !names.Add(job.Output)) throw new ArgumentException("Invalid or duplicate output name: " + job.Output);
            lines.Add(Quote(exe)+" --export-worldmap "+Quote(job.Map)+" "+Quote(data)+" \"%~dp0"+job.Output+"\" "+size+" "+mask+" >>\"%LOG%\" 2>&1");
            lines.Add("if errorlevel 1 goto :failed");
        }
        lines.AddRange(new[]{"echo Export completed. See log.", "echo Export completed >>\"%LOG%\"", "exit /b 0", ":failed", "set \"RC=%ERRORLEVEL%\"", "echo Export failed. Exit code: %RC%", "echo Export failed. Exit code: %RC% >>\"%LOG%\"", "exit /b %RC%"});
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try { File.WriteAllText(temp,string.Join("\r\n",lines)+"\r\n",new UTF8Encoding(false)); File.Move(temp,path,true); }
        finally { try { if(File.Exists(temp)) File.Delete(temp); } catch(IOException) {} catch(UnauthorizedAccessException) {} }
    }
}
