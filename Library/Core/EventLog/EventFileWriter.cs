using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;

namespace Core.EventLog;

public sealed class EventFileWriter : IAsyncDisposable
{
    private sealed record Pending(EventCategory Category, byte[] Bytes, TaskCompletionSource<bool> Completion);
    private sealed record Segment(FileStream Stream, string Path, long Opened, string Day);
    private readonly Channel<Pending> queue;
    private readonly Dictionary<EventCategory, Segment> segments = new();
    private readonly Dictionary<(EventCategory, string), int> nextParts = new();
    private readonly EventLogOptions options;
    private readonly EventSource source;
    private readonly Task worker;
    private readonly FileStream owner;
    private readonly string folder;
    private long durable, flushes, rejected;
    internal static readonly JsonSerializerOptions Json = EventLogFormat.Json;
    public string RunDirectory => folder;
    public Task Completion => worker;
    public long DurableEvents => Interlocked.Read(ref durable);
    public long DurableBatches => Interlocked.Read(ref flushes);
    public long RejectedEvents => Interlocked.Read(ref rejected);

    public EventFileWriter(EventLogOptions options, EventSource source, string? baseDirectory = null)
    {
        options.Validate();
        if (!options.Enabled) throw new ArgumentException("Writer is disabled");
        if (source.Role == EventServerRole.Unknown || source.GroupId < 0 || source.ChannelId < 0 || source.ZoneId < 0 || source.InstanceId < 0 || source.RunId == Guid.Empty) throw new ArgumentException("Invalid source");
        this.options = options; this.source = source;
        var root = Path.GetFullPath(Environment.ExpandEnvironmentVariables(options.Directory), Path.GetFullPath(baseDirectory ?? AppContext.BaseDirectory));
        folder = Path.Combine(root, source.GroupId == 0 ? "Global" : $"Group{source.GroupId:D2}", source.ServerRole, $"Channel{source.ChannelId:D2}-Zone{source.ZoneId:D2}-Instance{source.InstanceId:D2}", $"Run-{source.RunId:N}");
        Directory.CreateDirectory(folder);
        owner = new FileStream(Path.Combine(folder, ".owner"), FileMode.CreateNew, FileAccess.Write, FileShare.None);
        queue = Channel.CreateBounded<Pending>(new BoundedChannelOptions(options.QueueCapacity) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
        worker = Task.Run(RunAsync);
    }

    private Pending Prepare(ServiceEvent value)
    {
        var envelope = new EventEnvelope(EventLogFormat.Version(value), source, value with { TimestampUtc = value.TimestampUtc.ToUniversalTime() });
        EventLogFormat.ValidateEnvelope(envelope);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(envelope, Json);
        if (bytes.Length + 1 > options.MaxEventSizeKB * 1024) throw new ArgumentException("Event too large");
        return new(value.Category, bytes, new(TaskCreationOptions.RunContinuationsAsynchronously));
    }

    // Cancellation applies to admission only. After admission the task completes on durable flush or failure.
    public async Task WriteAsync(ServiceEvent value, CancellationToken cancellationToken = default)
    {
        var p = Prepare(value);
        await queue.Writer.WriteAsync(p, cancellationToken).ConfigureAwait(false);
        await p.Completion.Task.ConfigureAwait(false);
    }

    // Non-blocking admission for game loops. False is explicit rejection, not a successful write.
    public bool TryWrite(ServiceEvent value, out Task receipt)
    {
        var p = Prepare(value);
        if (queue.Writer.TryWrite(p)) { receipt = p.Completion.Task; return true; }
        Interlocked.Increment(ref rejected);
        receipt = Task.CompletedTask;
        return false;
    }

    private void Seal(EventCategory category)
    {
        var s = segments[category];
        s.Stream.Flush(true); s.Stream.Dispose();
        File.Move(s.Path, s.Path[..^8]);
        segments.Remove(category);
    }

    private void Rotate()
    {
        string day = DateTimeOffset.UtcNow.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        long now = Environment.TickCount64;
        foreach (var pair in segments.ToArray())
            if (now - pair.Value.Opened >= options.RotationIntervalMs || pair.Value.Day != day) Seal(pair.Key);
    }

    private void Append(Pending p)
    {
        Rotate();
        if (segments.TryGetValue(p.Category, out var s) && s.Stream.Length + p.Bytes.Length + 1 > options.MaxFileSizeMB * 1048576L)
        { Seal(p.Category); s = null; }
        if (s == null)
        {
            string day = DateTimeOffset.UtcNow.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
            string prefix = $"{EventLogFormat.Prefix(p.Category)}-{day}";
            var key = (p.Category, day);
            int i = nextParts.GetValueOrDefault(key);
            string path;
            do { path = Path.Combine(folder, prefix + (i == 0 ? "" : "_" + i.ToString("D4", CultureInfo.InvariantCulture)) + ".jsonl.writing"); i = checked(i + 1); }
            while (File.Exists(path) || File.Exists(path[..^8]));
            nextParts[key] = i;
            s = new Segment(new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read), path, Environment.TickCount64, day);
            segments.Add(p.Category, s);
        }
        s.Stream.Write(p.Bytes); s.Stream.WriteByte(10);
    }

    private void FlushBatch(List<Pending> batch)
    {
        if (batch.Count == 0) return;
        // Any earlier rotation already flushed its sealed segment. Flush all still-open segments before ACK.
        foreach (var s in segments.Values) s.Stream.Flush(true);
        Interlocked.Add(ref durable, batch.Count);
        Interlocked.Increment(ref flushes);
        foreach (var p in batch) p.Completion.TrySetResult(true);
        batch.Clear();
    }

    private async Task RunAsync()
    {
        var batch = new List<Pending>(options.BatchSize);
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(Math.Min(options.FlushIntervalMs, options.RotationIntervalMs)));
            var tick = timer.WaitForNextTickAsync().AsTask();
            var ready = queue.Reader.WaitToReadAsync().AsTask();
            while (true)
            {
                await Task.WhenAny(tick, ready).ConfigureAwait(false);
                if (tick.IsCompleted)
                {
                    await tick; FlushBatch(batch); Rotate();
                    tick = timer.WaitForNextTickAsync().AsTask();
                }
                if (!ready.IsCompleted) continue;
                if (!await ready) break;
                // Limit each drain pass so a continuous producer cannot starve timer/rotation.
                for (int i = 0; i < options.BatchSize && queue.Reader.TryRead(out var pending); i++)
                {
                    batch.Add(pending); Append(pending);
                    if (batch.Count >= options.BatchSize) FlushBatch(batch);
                }
                ready = queue.Reader.WaitToReadAsync().AsTask();
            }
            FlushBatch(batch);
            foreach (var category in segments.Keys.ToArray()) Seal(category);
        }
        catch (Exception ex)
        {
            queue.Writer.TryComplete(ex);
            foreach (var pending in batch) pending.Completion.TrySetException(ex);
            while (queue.Reader.TryRead(out var pending)) pending.Completion.TrySetException(ex);
            throw;
        }
        finally
        {
            try { foreach (var s in segments.Values) { try { s.Stream.Dispose(); } catch (IOException) { } } }
            finally { owner.Dispose(); }
        }
    }

    public async ValueTask DisposeAsync()
    {
        queue.Writer.TryComplete();
        await worker.ConfigureAwait(false);
    }
}
