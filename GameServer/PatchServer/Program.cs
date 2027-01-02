using System.Text.RegularExpressions;
using System.Text;
using Game.ZoneCommon;
if (!TopologyRuntime.TryPreparePatch(ref args, out bool preview))
{
    Environment.ExitCode = -1;
    return;
}
if (preview) return;
if (!ServerLogging.TryInitialize("PatchServer", out bool loggingConfigured))
{
    Environment.ExitCode = -1;
    return;
}
var builder = WebApplication.CreateBuilder(args);
if (loggingConfigured)
{
    builder.Logging.ClearProviders();
    builder.Logging.SetMinimumLevel(Microsoft.Extensions.Logging.LogLevel.Trace);
    builder.Logging.AddProvider(new ServerLogProvider());
}
if (TopologyRuntime.Read("PatchServer.appsettings.json") is string resolved)
    builder.Configuration.AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(resolved)));
var root = Path.GetFullPath(builder.Configuration["Patch:Root"] ?? throw new InvalidOperationException("Patch:Root required"));
var release = builder.Configuration["Patch:Release"] ?? throw new InvalidOperationException("Patch:Release required");
var hex = new Regex("\\A[0-9a-f]{64}\\z", RegexOptions.CultureInvariant);
if (!hex.IsMatch(release)) throw new InvalidOperationException("Invalid release ID");
string SafeFile(params string[] parts)
{
    var p = root;
    foreach (var part in parts.Prepend(""))
    {
        p = Path.Combine(p, part);
        if ((File.GetAttributes(p) & FileAttributes.ReparsePoint) != 0) throw new IOException("Reparse point");
    }
    return p;
}
var app = builder.Build();
app.MapGet("/v1/current", () => Results.Text(release, "text/plain"));
app.MapGet("/v1/releases/{id}/{name}", (string id, string name) =>
{
    if (id != release || (name != "release.json" && name != "release.sig")) return Results.NotFound();
    return Results.File(SafeFile("releases", id, name), "application/octet-stream");
});
app.MapGet("/v1/blobs/{hash}", (string hash) =>
{
    if (!hex.IsMatch(hash)) return Results.NotFound();
    try { return Results.File(SafeFile("blobs", hash), "application/octet-stream", enableRangeProcessing: true); }
    catch (FileNotFoundException) { return Results.NotFound(); }
    catch (DirectoryNotFoundException) { return Results.NotFound(); }
});
app.Run();
