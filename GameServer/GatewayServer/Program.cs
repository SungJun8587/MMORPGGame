// Program.cs : Gateway 서버 진입점.
using System;
using Core.Util;
using Game.ZoneCommon;

namespace Game.GatewayServer;

public static class Program
{
    public static int Main(string[] argv)
    {
        if (!TopologyRuntime.TryPrepare("GatewayServer", ref argv, out bool preview)) return -1;
        if (preview) return 0;
        if (!ServerLogging.TryInitialize("GatewayServer", out _)) return -1;
        try { return ServerMain.Run<GatewayOptions>(
            argv,
            System.IO.Path.Combine("Config", "gatewayserver_config.json"),
            () => new GatewayServerConfig(),
            ReadArgs,
            Start, readyRole: "gateway"); }
        finally { ServerEventLogging.Stop(); }
    }

    private static bool ReadArgs(MainArgs args, GatewayOptions o)
    {
        bool ok = true;
        ok &= args.ReadString("client-ip", ref o.ClientBindIp);
        ok &= args.ReadUShort("client-port", ref o.ClientPort, 1, 65535);
        ok &= args.ReadInt("max-clients", ref o.MaxClientSessions, 1, int.MaxValue);
        ok &= args.ReadInt("client-max-sessions-per-ip", ref o.ClientMaxSessionsPerIp, 0, int.MaxValue);
        ok &= args.ReadString("zone-ip", ref o.ZoneBindIp);
        ok &= args.ReadUShort("zone-port", ref o.ZonePort, 1, 65535);
        ok &= args.ReadInt("max-zones", ref o.MaxZoneSessions, 1, int.MaxValue);
        ok &= args.ReadUInt("heartbeat-ms", ref o.HeartbeatIntervalMs, 1, uint.MaxValue);
        ok &= args.ReadUInt("heartbeat-timeout-ms", ref o.HeartbeatTimeoutMs, 1, uint.MaxValue);
        ok &= args.ReadUInt("client-send-queue-bytes", ref o.ClientMaxSendQueueBytes, 0, uint.MaxValue);
        ok &= args.ReadInt("client-idle-timeout-ms", ref o.ClientIdleTimeoutMs, 0, int.MaxValue);
        return ok;
    }

    private static IServerHost? Start(GatewayOptions o)
    {
        o.GameDataDir = GameDataPath.Resolve(o.GameDataDir);
        ServerEventLogging.Start("GatewayServer");
        GatewayServerMain server = new GatewayServerMain();
        if (!server.Start(o))
        {
            LogManager.Error("GatewayServerMain.Start failed.");
            try { server.Dispose(); }
            catch (Exception ex) { LogManager.Error("[StartupCleanup] failed: {0}; inspect persistence and recovery before restart.", ex.GetType().Name); }
            return null;
        }
        server.StartTtlHeartbeat(TopologyRuntime.Instance ?? "01");
        Console.WriteLine($"GatewayServer started. client port={o.ClientPort}, zone port={o.ZonePort}. Press Ctrl+C to stop.");
        return server;
    }
}
