using System;
using System.IO;
using System.Text.Json;

namespace Game.ZoneCommon;

/// <summary>Per-launch readiness telemetry, not a lease or a durability guarantee.</summary>
public static class StartupReceipt
{
    public static bool TryWrite(string path, string role)
    {
        if (string.IsNullOrWhiteSpace(path)) return true;
        string? temporary = null;
        try
        {
            string full = Path.GetFullPath(path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            temporary = full + "." + Guid.NewGuid().ToString("N") + ".tmp";
            var scope = TopologyRuntime.Scope;
            File.WriteAllText(temporary, JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                processId = Environment.ProcessId,
                role,
                groupId = scope?.GroupId,
                channelId = scope?.ChannelId,
                gatewayId = scope?.GatewayId,
                instance = TopologyRuntime.Instance,
                readyUtc = DateTimeOffset.UtcNow
            }));
            File.Move(temporary, full, overwrite: false);
            return true;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("[Startup] readiness receipt failed: " + ex.GetType().Name);
            return false;
        }
        finally
        {
            if (temporary != null)
                try { File.Delete(temporary); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
