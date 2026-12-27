using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Game.Tool;

// Read-only TTL probe; a missing key or unreachable Redis is never treated as a healthy server.
internal static class ServerHeartbeatProbe
{
    internal sealed record Result(string Status, string Ttl, string Pid);
    internal static async Task<Dictionary<string, Result>> QueryAsync(string repositoryRoot, CancellationToken ct)
    {
        var path = Path.Combine(repositoryRoot, "GameTool", "Config", "RedisHeartbeatMonitor.json");
        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(path, ct));
        var root = document.RootElement;
        string host = root.TryGetProperty("host", out var h) ? h.GetString() ?? "127.0.0.1" : "127.0.0.1";
        int port = root.TryGetProperty("port", out var p) ? p.GetInt32() : 6379;
        int database = root.TryGetProperty("database", out var d) ? d.GetInt32() : 0;
        if (port is < 1 or > 65535 || database < 0) throw new InvalidDataException("Redis 설정 오류");
        var result = new Dictionary<string, Result>(StringComparer.OrdinalIgnoreCase);
        using var client = new TcpClient();
        await client.ConnectAsync(host, port, ct);
        using var stream = client.GetStream();
        var password = Environment.GetEnvironmentVariable("GAMETOOL_REDIS_PASSWORD");
        if (!string.IsNullOrEmpty(password))
        {
            await SendAsync(stream, ct, "AUTH", password);
            await ReadAsync(stream, ct);
        }
        if (database != 0)
        {
            await SendAsync(stream, ct, "SELECT", database.ToString(System.Globalization.CultureInfo.InvariantCulture));
            await ReadAsync(stream, ct);
        }
        foreach (var key in new[] { "server:account:01", "server:gateway:01", "server:zone:01" })
        {
            await SendAsync(stream, ct, "TTL", key);
            long ttl = Convert.ToInt64(await ReadAsync(stream, ct));
            string pid = "-";
            if (ttl >= 0)
            {
                await SendAsync(stream, ct, "HGET", key, "pid");
                pid = Convert.ToString(await ReadAsync(stream, ct)) ?? "-";
            }
            result[key] = new Result(ttl >= 0 ? "정상" : ttl == -2 ? "키 없음" : "만료 없음 (설정 오류)",
                ttl >= 0 ? ttl.ToString(System.Globalization.CultureInfo.InvariantCulture) + "초" : "-", pid);
        }
        return result;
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
