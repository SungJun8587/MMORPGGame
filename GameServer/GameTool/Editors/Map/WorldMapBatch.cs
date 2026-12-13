using System;
using System.IO;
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
            System.Windows.Forms.Application.EnableVisualStyles();
            using var explorer=new WorldExplorer(map,mapPath,data);
            explorer.ExportPng(output,size,mask);
            Console.WriteLine("Saved: "+output);
            return 0;
        }
        catch(Exception ex){Console.Error.WriteLine(ex);return 1;}
    }

    // Quote literal paths for cmd.exe; delayed expansion stays disabled.
    static string Quote(string value)
    {
        if(value.Contains('"')||value.Contains('\r')||value.Contains('\n'))throw new ArgumentException("Invalid batch path.");
        return "\""+value.Replace("%","%%")+"\"";
    }
    internal static void Write(string path,string exe,string map,string data,int size,int mask,string outputName)
    {
        string command=Quote(exe)+" --export-worldmap "+Quote(map)+" "+Quote(data)+" \"%~dp0"+outputName+"\" "+size+" "+mask;
        string script="@echo off\r\nchcp 65001 >nul\r\nsetlocal DisableDelayedExpansion\r\n"+command+"\r\nset \"RC=%ERRORLEVEL%\"\r\nif not \"%RC%\"==\"0\" echo Export failed. Exit code: %RC%\r\nexit /b %RC%\r\n";
        File.WriteAllText(path,script,new UTF8Encoding(false));
    }
}
