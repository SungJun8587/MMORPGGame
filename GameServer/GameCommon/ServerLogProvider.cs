using System;
using Core.Util;
using Microsoft.Extensions.Logging;

internal sealed class ServerLogProvider : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) => new Adapter(categoryName);
    public void Dispose() { }
    private sealed class Adapter(string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        private static LogType Map(LogLevel level) => level switch
        {
            LogLevel.Trace => LogType.Trace, LogLevel.Debug => LogType.Debug,
            LogLevel.Information => LogType.Info, LogLevel.Warning => LogType.Warning,
            _ => LogType.Error
        };
        public bool IsEnabled(LogLevel level) => level != LogLevel.None && LogManager.Instance.IsEnabled(Map(level));
        public void Log<TState>(LogLevel level, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(level)) return;
            LogManager.Instance.Write(Map(level), true, "[{0}] {1}{2}", category,
                formatter(state, exception), exception == null ? "" : " [" + exception.GetType().Name + "]");
        }
    }
}
