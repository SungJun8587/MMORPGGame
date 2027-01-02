using System;
using System.Diagnostics;
using GameViewer.Core.Config;
using global::Core.Util;

namespace GameViewer.App;

internal sealed class ViewerLogLifetime : IDisposable
{
    private bool _started;
    private bool _crash;
    internal static ViewerLogLifetime Start()
    {
        var lifetime = new ViewerLogLifetime();
        try
        {
            var settings = ViewerLoggingSettings.Current;
            LogManager.Instance.Create(settings.Common, AppContext.BaseDirectory, "Runtime", $"Run-{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}-{Environment.ProcessId}");
            lifetime._started = true;
            if (settings.Common.Enabled && settings.CrashEnabled) { CrashLog.Install(); lifetime._crash = true; }
            LogManager.Info("GameViewer started. PID={0}", Environment.ProcessId);
        }
        catch (Exception ex) { Trace.WriteLine("Logging initialization failed: " + ex); }
        return lifetime;
    }
    public void Dispose()
    {
        if (_crash) CrashLog.Uninstall();
        if (_started) { LogManager.Info("GameViewer stopped."); LogManager.Instance.Shutdown(); }
    }
}
