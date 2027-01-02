using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;

namespace Core.Util;

public sealed record LogFileStatus(string Prefix, string Directory, string? CurrentFile,
    long FileFailures, long SkippedLines, long FallbackSwitches, string? LastFailure);
public sealed record LogCleanupStatus(DateTime UtcTime, int DeletedFiles, long RemainingBytes, int FailedOperations)
{
    public bool Limited { get; init; }
}

// Only use dedicated, single-owner instance directories. Never recurse into other applications.
internal sealed class LogRetentionManager : IDisposable
{
    private readonly string[] _directories;
    private readonly int _days, _errorDays;
    private readonly long _limit;
    private readonly Timer _timer;
    private readonly object _gate = new();
    private bool _disposed;
    private LogCleanupStatus? _status;
    public LogCleanupStatus? Status => Volatile.Read(ref _status);

    public LogRetentionManager(string directory, string? fallback, LogSettings settings, Func<LogFileStatus[]> active)
    {
        _directories = new[] { directory, fallback ?? directory }.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        _days = settings.RetentionDays;
        _errorDays = settings.ErrorRetentionDays;
        _limit = (long)settings.MaxTotalSizeMB * 1024 * 1024;
        _timer = new Timer(_ => Run(), null, TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(settings.CleanupIntervalMinutes));
    }

    public void Run()
    {
        if (!Monitor.TryEnter(_gate)) return;
        try
        {
            if (_disposed) return;
            Volatile.Write(ref _status, LogArchiveMaintenance.CleanupRuns(_directories[0],
                _directories.Length > 1 ? _directories[1] : null, _days, _errorDays, _limit));
        }
        finally { Monitor.Exit(_gate); }
    }

    public void Dispose()
    {
        _timer.Dispose();
        lock (_gate) _disposed = true;
    }
}
