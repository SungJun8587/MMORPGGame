using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Game.Tool;

// Read-only Redis RESP2 monitor. Does not require a Redis client NuGet package.
internal sealed class RedisHeartbeatMonitorDialog : Form
{
    private sealed class Options
    {
        public string Host { get; set; } = "127.0.0.1";
        public int Port { get; set; } = 6379;
        public int Database { get; set; }
        public int RefreshSeconds { get; set; } = 5;
        public List<string> Keys { get; set; } = new() { "server:account:01", "server:gateway:01", "server:zone:01" };
    }

    private readonly string path;
    private Options options = new();
    private readonly DataGridView grid = new() { Dock = DockStyle.Fill, ReadOnly = true,
        AllowUserToAddRows = false, AllowUserToDeleteRows = false,
        AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill };
    private readonly Label message = new() { Dock = DockStyle.Bottom, Height = 32, TextAlign = ContentAlignment.MiddleLeft };
    private readonly System.Windows.Forms.Timer timer = new();
    private readonly Button refresh = new() { Text = "지금 조회", AutoSize = true };
    private readonly Button reload = new() { Text = "설정 다시 읽기", AutoSize = true };
    private bool busy;
    private bool disposed;

    public RedisHeartbeatMonitorDialog(string repositoryRoot)
    {
        Text = "Redis 서버 생존 모니터";
        Width = 980; Height = 420; MinimumSize = new Size(700, 300);
        StartPosition = FormStartPosition.CenterParent;
        path = Path.Combine(repositoryRoot, "GameTool", "Config", "RedisHeartbeatMonitor.json");
        grid.Columns.Add("key", "Redis Key");
        grid.Columns.Add("status", "상태");
        grid.Columns.Add("ttl", "TTL(초)");
        grid.Columns.Add("pid", "PID");
        grid.Columns.Add("instance", "Instance ID");
        grid.Columns.Add("last", "마지막 갱신");
        var bar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 42, Padding = new Padding(8) };
        bar.Controls.Add(refresh); bar.Controls.Add(reload);
        Controls.Add(grid); Controls.Add(message); Controls.Add(bar);
        refresh.Click += async (_, _) => await UpdateAsync();
        reload.Click += async (_, _) => { LoadOptions(); await UpdateAsync(); };
        timer.Tick += async (_, _) => await UpdateAsync();
        Shown += async (_, _) => { LoadOptions(); timer.Start(); await UpdateAsync(); };
        FormClosed += (_, _) => { disposed = true; timer.Stop(); timer.Dispose(); };
    }

    private void LoadOptions()
    {
        try
        {
            options = File.Exists(path)
                ? JsonSerializer.Deserialize<Options>(File.ReadAllText(path), new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new Options()
                : new Options();
            if (options.Port < 1 || options.Port > 65535 || options.Database < 0 || options.RefreshSeconds < 1 || options.Keys == null)
                throw new InvalidDataException("Redis 모니터 설정 값이 올바르지 않습니다.");
            timer.Interval = checked(Math.Min(options.RefreshSeconds, 3600) * 1000);
            grid.Rows.Clear();
            foreach (var key in options.Keys)
                if (!string.IsNullOrWhiteSpace(key)) grid.Rows.Add(key, "확인 전", "-", "-", "-", "-");
            message.Text = $"Redis {options.Host}:{options.Port} / DB {options.Database} / {options.RefreshSeconds}초 간격";
        }
        catch (Exception ex)
        {
            timer.Stop();
            message.Text = "설정 오류: " + ex.Message;
        }
    }

    private async Task UpdateAsync()
    {
        if (busy || disposed) return;
        busy = true;
        refresh.Enabled = false;
        try
        {
            using var client = new TcpClient();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await client.ConnectAsync(options.Host, options.Port, timeout.Token);
            using var stream = client.GetStream();
            string? password = Environment.GetEnvironmentVariable("GAMETOOL_REDIS_PASSWORD");
            if (!string.IsNullOrEmpty(password))
            {
                await SendAsync(stream, timeout.Token, "AUTH", password);
                await ReadAsync(stream, timeout.Token);
            }
            if (options.Database != 0)
            {
                await SendAsync(stream, timeout.Token, "SELECT", options.Database.ToString());
                await ReadAsync(stream, timeout.Token);
            }
            foreach (DataGridViewRow row in grid.Rows)
            {
                var key = Convert.ToString(row.Cells[0].Value) ?? "";
                await SendAsync(stream, timeout.Token, "TTL", key);
                var ttlValue = await ReadAsync(stream, timeout.Token);
                long ttl = Convert.ToInt64(ttlValue);
                row.Cells[2].Value = ttl >= 0 ? ttl.ToString() : ttl.ToString();
                row.Cells[1].Value = ttl >= 0 ? "RUNNING" : ttl == -2 ? "EXPIRED" : "NO TTL";
                row.Cells[3].Value = "-"; row.Cells[4].Value = "-"; row.Cells[5].Value = "-";
                if (ttl >= 0)
                {
                    await SendAsync(stream, timeout.Token, "HGETALL", key);
                    if (await ReadAsync(stream, timeout.Token) is List<object?> fields)
                    {
                        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        for (int i = 0; i + 1 < fields.Count; i += 2)
                            values[Convert.ToString(fields[i]) ?? ""] = Convert.ToString(fields[i + 1]) ?? "";
                        row.Cells[3].Value = Field(values, "pid", "processId");
                        row.Cells[4].Value = Field(values, "instanceId", "instance_id");
                        row.Cells[5].Value = Field(values, "lastHeartbeatUtc", "lastSeenUtc", "updatedAtUtc", "lastHeartbeat");
                    }
                }
            }
            message.Text = "마지막 조회: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " (TTL은 서버 생존의 간접 신호입니다.)";
        }
        catch (Exception ex)
        {
            foreach (DataGridViewRow row in grid.Rows)
            {
                row.Cells[1].Value = "UNKNOWN";
                row.Cells[2].Value = "-";
                row.Cells[3].Value = "-"; row.Cells[4].Value = "-"; row.Cells[5].Value = "-";
            }
            message.Text = "Redis 조회 실패 (UNKNOWN): " + ex.Message;
        }
        finally { busy = false; if (!disposed) refresh.Enabled = true; }
    }

    private static string Field(Dictionary<string, string> values, params string[] names)
    {
        foreach (var name in names) if (values.TryGetValue(name, out var value)) return value;
        return "-";
    }

    private static async Task SendAsync(NetworkStream stream, CancellationToken ct, params string[] args)
    {
        var builder = new StringBuilder().Append('*').Append(args.Length).Append("\r\n");
        foreach (var arg in args)
        {
            var bytes = Encoding.UTF8.GetByteCount(arg);
            builder.Append('$').Append(bytes).Append("\r\n").Append(arg).Append("\r\n");
        }
        await stream.WriteAsync(Encoding.UTF8.GetBytes(builder.ToString()), ct);
    }

    private static async Task<object?> ReadAsync(NetworkStream stream, CancellationToken ct)
    {
        var prefix = (char)await ReadByteAsync(stream, ct);
        var line = await ReadLineAsync(stream, ct);
        switch (prefix)
        {
            case '+': return line;
            case '-': throw new IOException("Redis: " + line);
            case ':': return long.Parse(line, System.Globalization.CultureInfo.InvariantCulture);
            case '$':
                int size = int.Parse(line, System.Globalization.CultureInfo.InvariantCulture);
                if (size == -1) return null;
                if (size < 0 || size > 1024 * 1024) throw new IOException("Invalid Redis bulk length");
                var data = new byte[size];
                await stream.ReadExactlyAsync(data, ct);
                if (await ReadByteAsync(stream, ct) != 13 || await ReadByteAsync(stream, ct) != 10)
                    throw new IOException("Invalid Redis bulk terminator");
                return Encoding.UTF8.GetString(data);
            case '*':
                int count = int.Parse(line, System.Globalization.CultureInfo.InvariantCulture);
                if (count == -1) return null;
                if (count < 0 || count > 2048) throw new IOException("Invalid Redis array length");
                var items = new List<object?>();
                for (int i = 0; i < count; i++) items.Add(await ReadAsync(stream, ct));
                return items;
            default: throw new IOException("Invalid Redis response");
        }
    }

    private static async Task<int> ReadByteAsync(NetworkStream stream, CancellationToken ct)
    {
        var b = new byte[1];
        if (await stream.ReadAsync(b, ct) != 1) throw new EndOfStreamException();
        return b[0];
    }

    private static async Task<string> ReadLineAsync(NetworkStream stream, CancellationToken ct)
    {
        using var memory = new MemoryStream();
        while (true)
        {
            int b = await ReadByteAsync(stream, ct);
            if (b == 13)
            {
                if (await ReadByteAsync(stream, ct) != 10) throw new IOException("Invalid Redis line ending");
                return Encoding.UTF8.GetString(memory.ToArray());
            }
            if (memory.Length >= 1024 * 1024) throw new IOException("Redis line too long");
            memory.WriteByte((byte)b);
        }
    }
}
