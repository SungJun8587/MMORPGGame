// Program.cs : 맵 에디터 시작점.
//   MapEditor <맵.json> [GameData 폴더] [존 ID]
// 맵 파일이 없으면 존 ID 로 400x500 빈 맵을 새로 만든다(저장할 때 파일이 생긴다). Atlas.json 이 맵 파일 옆에 있으면 스프라이트를 쓴다.
using System;
using System.IO;
using Game.MapCore;

namespace Game.MapEditor;

public static class Program
{
    private static int Sample(string[] args)
    {
        if (args.Length < 3 || !uint.TryParse(args[1], out uint zone) || zone == 0) { Console.WriteLine("usage: MapEditor --sample <zone id> <out.map.json> [width height]"); return 2; }
        int w = 120, h = 150;
        if (args.Length >= 5 && (!int.TryParse(args[3], out w) || !int.TryParse(args[4], out h) || w < 16 || h < 16 || (long)w * h > MapFile.MaxCells)) { Console.WriteLine("width and height must be numbers between 16 and the map size limit"); return 2; }
        MapFile m = SampleMap.Build(zone, w, h);
        string dir = Path.GetDirectoryName(Path.GetFullPath(args[2])) ?? ".";
        Directory.CreateDirectory(dir);
        if (!MapIo.Save(args[2], m, out string err)) { Console.WriteLine("cannot write: " + err); return 1; }
        Console.WriteLine("sample map for zone " + zone + " (" + w + "x" + h + " tiles, world " + m.WorldWidth + "x" + m.WorldHeight + ", " + m.Objects.Count + " objects) written to " + args[2]);
        return 0;
    }

    [STAThread]
    public static int Main(string[] args)
    {
        try
        {
            var settings = Game.Tool.ToolLogPaths.Settings;
            Core.Util.LogManager.Instance.Create(settings, AppContext.BaseDirectory, "Runtime", $"Run-{DateTime.UtcNow:yyyyMMdd-HHmmss-fffffff}-{Environment.ProcessId}");
            Core.Util.LogManager.Info("GameTool started.");
            return Run(args);
        }
        catch (Exception ex)
        {
            string? log = ErrorLog.Write(ex);
            Console.Error.WriteLine(ex);
            if (log != null) Console.Error.WriteLine("Error log: " + log);
            if (args.Length == 0 || !args[0].StartsWith("--", StringComparison.Ordinal) || args[0] == "--explore")
                try { System.Windows.Forms.MessageBox.Show(ex.Message + (log == null ? "" : "\n" + log), "GameTool error"); } catch { }
            return 1;
        }
        finally { Core.Util.LogManager.Instance.Shutdown(); }
    }

    private static int Run(string[] args)
    {
        if (args.Length == 1 && (args[0] == "--help" || args[0] == "-h"))
        {
            Console.WriteLine("GameTool [map.json [GameData [zone id]]]");
            Console.WriteLine("GameTool --explore <map.json> [GameData]");
            Console.WriteLine("Commands: --sample, --atlas, --compile-landscape, --export-worldmap");
            return 0;
        }
        if (args.Length == 0)
        {
            System.Windows.Forms.Application.SetUnhandledExceptionMode(System.Windows.Forms.UnhandledExceptionMode.ThrowException);
            System.Windows.Forms.Application.EnableVisualStyles();
            System.Windows.Forms.Application.SetCompatibleTextRenderingDefault(false);
            Game.Tool.InteractionCursor.Install();
            Game.Tool.ToolTheme.Install();
            System.Windows.Forms.Application.Run(new Game.Tool.ToolHome());
            return 0;
        }
        return RunMap(args);
    }

    internal static int RunMap(string[] args)
    {
        if (args.Length >= 1 && args[0] == "--compile-landscape") return Game.Tool.LandscapeCompiler.Run(args);
        if (args.Length >= 1 && args[0] == "--export-worldmap") return WorldMapBatch.Run(args);
        if (args.Length >= 1 && args[0] == "--atlas") return AtlasTool.Run(args);
        if (args.Length >= 1 && args[0] == "--sample") return Sample(args);
        if (args.Length >= 1 && args[0] == "--zone1") { Console.WriteLine("Legacy Zone1 generator disabled; edit the installed compact map instead."); return 2; }
        if (args.Length < 1)
        {
            Console.WriteLine("usage: MapEditor <map.json> [GameData folder] [zone id]");
            Console.WriteLine("       MapEditor --zone1 is disabled; edit the installed map instead.");
            Console.WriteLine("       MapEditor --sample <zone id> <out.map.json> [width height]   (test map: pond, path, plaza, forest)");
            Console.WriteLine("       MapEditor --atlas <sheet.png> [--out <folder>] [--gap N] [--min N] [--bg auto|RRGGBB] [--tol N] [--prefix name_]");
            return 2;
        }
        bool explore = args[0] == "--explore";
        if (explore) { args = args[1..]; if (args.Length == 0) return 2; }
        string path = Path.GetFullPath(args[0]);
        if (explore && !File.Exists(path)) { Console.WriteLine("Map not found: " + path); return 2; }
        string? dataDir = args.Length >= 2 ? Path.GetFullPath(args[1]) : null;
        MapFile? map;
        bool recovered = false;
        if (File.Exists(path))
        {
            map = MapIo.Load(path, out string err);
            if (map == null || !MapRecovery.Valid(map, 0))
            {
                if (explore) { Console.WriteLine("cannot open " + path + ": " + err); return 1; }
                try { map = MapRecovery.Choose(path, 0, false); }
                catch (Exception ex) { Console.WriteLine("Recovery failed: " + ex.Message); return 1; }
                if (map == null) { Console.WriteLine("cannot open " + path + ": " + err); return 1; }
                recovered = true;
            }
        }
        else
        {
            uint zone = 0;
            if (args.Length >= 3 && !uint.TryParse(args[2], out zone)) { Console.WriteLine("zone id must be a number"); return 2; }
            if (zone == 0) { Console.WriteLine("map file not found; pass a zone id as the 3rd argument to create a new map"); return 2; }
            map = DefaultMap.Create(zone);
            Console.WriteLine("new map for zone " + zone + " (" + map.Width + "x" + map.Height + ", tile " + map.TileSize + ")");
        }
        Game.Tool.InteractionCursor.Install();
        if (explore)
        {
            System.Windows.Forms.Application.EnableVisualStyles();
            using var form = new WorldExplorer(map, path, dataDir);
            System.Windows.Forms.Application.Run(form);
            if (!form.EditRequested) return 0;
        }
        string atlas = Path.Combine(Path.GetDirectoryName(path) ?? ".", "Atlas.json");
        if (!File.Exists(atlas)) atlas = Path.Combine(Game.MapCore.MapAssetPaths.Resolve(Path.GetDirectoryName(Path.GetDirectoryName(Path.GetFullPath(path))) ?? "."), "Atlas.json");
        if (!recovered)
        {
            try
            {
                var candidate = MapRecovery.Choose(path, map.ZoneId, true);
                if (candidate != null) { map = candidate; recovered = true; }
            }
            catch (Exception ex) { System.Windows.Forms.MessageBox.Show("Recovery check failed: " + ex.Message); }
        }
        (float X, float Y)? focus = null;
        if (args.Length >= 3 && args[2] == "--focus")
        {
            if (args.Length != 5 ||
                !float.TryParse(args[3], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float fx) ||
                !float.TryParse(args[4], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float fy) ||
                !float.IsFinite(fx) || !float.IsFinite(fy))
            {
                Console.Error.WriteLine("usage: GameTool <map.json> <GameData> --focus <X> <Y>");
                return 2;
            }
            focus = (fx, fy);
        }
        using (EditorWindow w = new EditorWindow(map, path, dataDir, atlas))
        {
            if (focus.HasValue) w.FocusAuditLocation(focus.Value.X, focus.Value.Y);
            if (recovered) w.MarkRecovered();
            w.Run();
        }
        return 0;
    }
}
