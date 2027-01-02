using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using Core.Util;

namespace Game.ZoneCommon;

public static class ServerLogging
{
    internal static LogSettings? Read(JsonObject defaults, string role)
    {
        var section = defaults[role] as JsonObject;
        if (defaults["Logging"] == null && section?["Logging"] == null) return null;
        using var root = JsonDocument.Parse(defaults.ToJsonString());
        var settings = LogSettings.Read(root.RootElement);
        if (section != null)
        {
            using var local = JsonDocument.Parse(section.ToJsonString());
            settings = LogSettings.Read(local.RootElement, settings);
        }
        return settings;
    }

    // Explicit topology snapshot wins. Legacy launches use repository/deployed defaults.
    public static bool TryInitialize(string role, out bool configured)
    {
        configured = false;
        try
        {
            var settings = TopologyRuntime.LoggingSettings;
            if (!TopologyRuntime.Enabled)
            {
                string path = Path.Combine(AppContext.BaseDirectory, "Config", "ServerDefaults.json");
                for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
                {
                    if (!Directory.Exists(Path.Combine(dir.FullName, "GatewayServer")) ||
                        !Directory.Exists(Path.Combine(dir.FullName, "ZoneServer"))) continue;
                    path = Path.Combine(dir.FullName, "Config", "ServerDefaults.json");
                    break;
                }
                if (File.Exists(path)) settings = Read(JsonNode.Parse(File.ReadAllText(path))!.AsObject(), role);
            }
            if (settings == null) return true;
            string[] segments;
            if ((role == "GatewayServer" || role == "ZoneServer") && TopologyRuntime.Scope is { } scope && TopologyRuntime.Instance is { } instance)
                segments = new[] { $"Group{scope.GroupId:D2}", $"Channel{scope.ChannelId:D2}", role,
                    "Instance" + instance.Substring(instance.LastIndexOf(':') + 1) };
            else if (role == "GatewayServer" || role == "ZoneServer")
                segments = new[] { role, "Legacy", "PID" + Environment.ProcessId };
            else segments = new[] { role };
            // Stable topology identity plus unique process run prevents concurrent writers.
            segments = System.Linq.Enumerable.ToArray(System.Linq.Enumerable.Append(segments,
                $"Run-{DateTime.UtcNow:yyyyMMddHHmmssfff}-{Environment.ProcessId}"));
            LogManager.Instance.Create(settings, AppContext.BaseDirectory, segments);
            configured = true;
            return true;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("[Logging] initialization rejected: " + ex.GetType().Name);
            return false;
        }
    }

}
