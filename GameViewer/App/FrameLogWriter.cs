using System;
using System.Collections.Concurrent;
using System.IO;
using System.Text;
using System.Threading;

namespace GameViewer.App
{
    // A slow disk must not block the WinForms render thread.
    internal sealed class FrameLogWriter : IDisposable
    {
        private readonly BlockingCollection<string> _queue = new(1024);
        private readonly Thread _worker;
        private readonly string _path;
        private long _dropped;
        private int _closed, _disposed;

        internal FrameLogWriter(string path)
        {
            _path = path;
            _worker = new Thread(WriteLoop) { IsBackground = true, Name = "GameViewer.FrameLog" };
            _worker.Start();
        }

        internal void Enqueue(string line)
        {
            if (Volatile.Read(ref _closed) != 0) return;
            try { if (!_queue.TryAdd(line)) Interlocked.Increment(ref _dropped); }
            catch (InvalidOperationException) { } // closed concurrently
        }

        private void WriteLoop()
        {
            try
            {
                // Remain lazy: no file until the first diagnostic.
                if (!_queue.TryTake(out var line, Timeout.Infinite)) return;
                Directory.CreateDirectory(Path.GetDirectoryName(_path));
                using var writer = new StreamWriter(_path, append: true, new UTF8Encoding(true), 32768);
                do
                {
                    writer.WriteLine(line);
                    for (int i = 0; i < 127 && _queue.TryTake(out var next); ++i) writer.WriteLine(next);
                    long dropped = Interlocked.Exchange(ref _dropped, 0);
                    if (dropped != 0) writer.WriteLine($"{DateTime.Now:O} RP49 LOG-DROPPED count={dropped}");
                    writer.Flush();
                } while (_queue.TryTake(out line, Timeout.Infinite));
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.WriteLine("Performance log writer stopped: " + ex);
                Interlocked.Exchange(ref _closed, 1);
                _queue.CompleteAdding();
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            if (Interlocked.Exchange(ref _closed, 1) == 0) _queue.CompleteAdding();
            // Bound shutdown latency. Never dispose the queue while the writer uses it.
            if (_worker.Join(2000)) _queue.Dispose();
        }
    }
}
