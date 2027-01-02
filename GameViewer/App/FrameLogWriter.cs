using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using global::Core.Util;
using GameViewer.Core.Config;

namespace GameViewer.App
{
    // All disk work takes place on the worker, never on the render thread.
    internal sealed class FrameLogWriter : IDisposable
    {
        private readonly BlockingCollection<string> _queue = new(1024);
        private readonly Thread _worker;
        private readonly string _path;
        private readonly ViewerLoggingSettings _settings;
        private readonly long _limit;
        private static readonly Encoding Utf8 = new UTF8Encoding(true);
        private StreamWriter _writer;
        private string _directory;
        private int _part;
        private long _bytes, _dropped, _retryAt, _cleanupAt;
        private int _closed, _disposed;

        internal FrameLogWriter(string path, ViewerLoggingSettings settings)
        {
            _path = path;
            _directory = Path.GetDirectoryName(path);
            _settings = settings;
            _limit = settings.FrameMaxFileSizeMB * 1048576L;
            _worker = new Thread(WriteLoop) { IsBackground = true, Name = "GameViewer.FrameLog" };
            _worker.Start();
        }

        internal void Enqueue(string line)
        {
            if (Volatile.Read(ref _closed) != 0) return;
            try { if (!_queue.TryAdd(line)) Interlocked.Increment(ref _dropped); }
            catch (InvalidOperationException) { }
        }

        private void Close()
        {
            try { _writer?.Dispose(); }
            catch (Exception ex) { Trace.WriteLine("Frame log close: " + ex.Message); }
            _writer = null;
        }

        private void Open()
        {
            System.IO.Directory.CreateDirectory(_directory);
            while (true)
            {
                string name = _part == 0 ? Path.GetFileName(_path) :
                    Path.GetFileNameWithoutExtension(_path) + "_" + _part.ToString("D4", System.Globalization.CultureInfo.InvariantCulture) + ".log";
                string path = Path.Combine(_directory, name);
                if (File.Exists(path)) { _part++; continue; }
                var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite);
                try { _writer = new StreamWriter(stream, Utf8, 32768); }
                catch { stream.Dispose(); throw; }
                _bytes = Utf8.GetPreamble().Length;
                return;
            }
        }

        private bool Write(string line, bool retry = true)
        {
            if (Environment.TickCount64 < _retryAt) return false;
            bool started = false;
            try
            {
                long size = Utf8.GetByteCount(line) + Utf8.GetByteCount(Environment.NewLine);
                if (_writer != null && _limit > 0 && _bytes + size > _limit)
                { Close(); _part++; }
                if (_writer == null) Open();
                started = true;
                _writer.WriteLine(line);
                _bytes += size;
                return true;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is NotSupportedException)
            {
                bool switched = Fail(ex);
                return retry && !started && switched && Write(line, false);
            }
        }

        private bool Fail(Exception ex)
        {
            Close();
            _part++;
            Trace.WriteLine("Frame log write failure: " + ex.Message);
            string alternate = _settings.FrameFallbackDirectory;
            if (!string.IsNullOrWhiteSpace(alternate) && !string.Equals(_directory, alternate, StringComparison.OrdinalIgnoreCase))
            {
                _directory = alternate;
                _part = 0;
                return true;
            }
            _retryAt = Environment.TickCount64 + 5000;
            return false;
        }

        private void WriteLoop()
        {
            try
            {
                while (_queue.TryTake(out var line, Timeout.Infinite))
                {
                    int written = 0;
                    if (Write(line)) written++; else Interlocked.Increment(ref _dropped);
                    for (int i = 0; i < 127 && _queue.TryTake(out var next); ++i)
                        if (Write(next)) written++; else Interlocked.Increment(ref _dropped);
                    long dropped = Interlocked.Exchange(ref _dropped, 0);
                    if (dropped != 0 && !Write($"{DateTime.Now:O} RP49 LOG-DROPPED count={dropped}"))
                        Interlocked.Add(ref _dropped, dropped);
                    try { _writer?.Flush(); }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                    { Interlocked.Add(ref _dropped, written); Fail(ex); }
                    if (_settings.Common.AutoCleanup && Environment.TickCount64 >= _cleanupAt)
                    {
                        _cleanupAt = Environment.TickCount64 + _settings.Common.CleanupIntervalMinutes * 60000L;
                        LogArchiveMaintenance.CleanupFrames(_settings.FrameDirectory, _settings.FrameFallbackDirectory,
                            _settings.FrameRetentionDays, _settings.FrameMaxTotalSizeMB);
                    }
                }
            }
            catch (Exception ex) { Trace.WriteLine("Frame log worker: " + ex); }
            finally
            {
                Interlocked.Exchange(ref _closed, 1);
                _queue.CompleteAdding();
                Close();
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            Interlocked.Exchange(ref _closed, 1);
            _queue.CompleteAdding();
            if (_worker.Join(2000)) _queue.Dispose();
        }
    }
}
