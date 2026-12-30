using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Game.Tool;

/// <summary>Shared read-only Redis RESP2 probe. TTL is a liveness signal, never process ownership or readiness.</summary>
internal static class ServerHeartbeatProbe
{
    internal sealed class Options
    {
        public Options() { }
        public string Host { get; set; } = "127.0.0.1";
        public int Port { get; set; } = 6379;
        public int Database { get; set; }
        public int RefreshSeconds { get; set; } = 5;
        public int TimeoutSeconds { get; set; } = 4;
        public int WarningTtlSeconds { get; set; } = 2;
        public List<string> Keys { get; set; } = new() { "server:account:01", "server:gateway:01", "server:zone:01" };
        // Explicit binding when multiple instances exist. Unmapped rows are not assigned a different Zone.
        public Dictionary<string, string> LocalServerKeys { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        public string? KeyFor(string server)
        {
            var mapping = LocalServerKeys.FirstOrDefault(p => p.Key.Equals(server, StringComparison.OrdinalIgnoreCase));
            if (mapping.Key != null) return mapping.Value;
            string? conventional = server == "Account" ? "server:account:01" : server == "Gateway" ? "server:gateway:01" : server == "Patch" ? "server:patch:01" : null;
            if (server.StartsWith("Zone ", StringComparison.OrdinalIgnoreCase) && int.TryParse(server[5..], out int zone) && zone > 0)
                conventional = "server:zone:" + zone.ToString("D2", CultureInfo.InvariantCulture);
            return conventional != null && Keys.Contains(conventional, StringComparer.Ordinal) ? conventional : null;
        }
    }

    internal sealed record Result(string Status, long? TtlMilliseconds, string Pid, string Instance, string Host,
        string LastHeartbeat, string Detail)
    {
        public string GroupId { get; init; } = "-";
        public string ChannelId { get; init; } = "-";
        public string GatewayId { get; init; } = "-";
        public string LogicalInstance { get; init; } = "-";
        public string Role { get; init; } = "-";
        public bool LiveTtl => TtlMilliseconds.HasValue && TtlMilliseconds.Value >= 0;
        public string Ttl => LiveTtl ? (TtlMilliseconds!.Value / 1000.0).ToString("F1", CultureInfo.InvariantCulture) + "초" : "-";
    }

    internal sealed record Snapshot(Options Settings, DateTimeOffset CheckedAt, double ElapsedMs, Dictionary<string, Result> Results);

    internal static string SettingsPath(string repositoryRoot)
    {
        string source = Path.Combine(repositoryRoot, "GameTool", "Config", "RedisHeartbeatMonitor.json");
        return File.Exists(source) ? source : Path.Combine(AppContext.BaseDirectory, "Config", "RedisHeartbeatMonitor.json");
    }

    internal static Options Load(string repositoryRoot)
    {
        string path = SettingsPath(repositoryRoot);
        return ParseOptions(File.ReadAllText(path));
    }

    internal static Options ParseOptions(string text)
    {
        var value = JsonSerializer.Deserialize<Options>(text, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidDataException("Redis 설정 내용 없음");
        if (string.IsNullOrWhiteSpace(value.Host) || value.Port is < 1 or > 65535 || value.Database < 0 ||
            value.RefreshSeconds is < 1 or > 3600 || value.TimeoutSeconds is < 1 or > 30 ||
            value.WarningTtlSeconds is < 0 or > 3600 || value.Keys == null || value.Keys.Count is < 1 or > 128 ||
            value.Keys.Any(k => string.IsNullOrWhiteSpace(k) || k.Length > 256 || k.Any(char.IsControl)) ||
            value.Keys.Distinct(StringComparer.Ordinal).Count() != value.Keys.Count ||
            value.LocalServerKeys == null || value.LocalServerKeys.Keys.Distinct(StringComparer.OrdinalIgnoreCase).Count() != value.LocalServerKeys.Count ||
            value.LocalServerKeys.Values.Distinct(StringComparer.Ordinal).Count() != value.LocalServerKeys.Count ||
            value.LocalServerKeys.Any(p => string.IsNullOrWhiteSpace(p.Key) || !value.Keys.Contains(p.Value, StringComparer.Ordinal)))
            throw new InvalidDataException("Redis 모니터 설정 값 또는 LocalServerKeys 매핑 오류");
        return value;
    }

    internal static Task<Snapshot> QueryAsync(string repositoryRoot, CancellationToken ct) => QueryAsync(Load(repositoryRoot), ct);

    internal static Task<Snapshot> QueryAsync(Options settings, CancellationToken ct) =>
        QueryCoreAsync(settings, Environment.GetEnvironmentVariable("GAMETOOL_REDIS_PASSWORD"), false, ct);

    // The topology probe uses the declared Global Redis and its specific password
    // environment variable instead of legacy monitor configuration. Plain RESP only
    // goes to an explicitly verified loopback IP (no remote credentials).
    internal static Task<Snapshot> QueryTopologyAsync(Options settings, string? passwordEnv, CancellationToken ct)
    {
        if (!DatabaseDiagnostics.IsLoopback(settings.Host)) throw new InvalidDataException("Remote topology Redis monitoring requires a TLS-aware probe.");
        string? password = passwordEnv == null ? null : Environment.GetEnvironmentVariable(passwordEnv);
        if (passwordEnv != null && string.IsNullOrWhiteSpace(password)) throw new InvalidDataException("Global Redis password environment variable is missing.");
        return QueryCoreAsync(settings, password, true, ct);
    }

    private static async Task<Snapshot> QueryCoreAsync(Options settings, string? password, bool loopbackOnly, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(settings.TimeoutSeconds));
        var token = timeout.Token;
        var watch = Stopwatch.StartNew();
        var result = new Dictionary<string, Result>(StringComparer.Ordinal);
        using var client = new TcpClient();
        if (loopbackOnly)
        {
            var ip = settings.Host.Equals("localhost",StringComparison.OrdinalIgnoreCase) ? System.Net.IPAddress.Loopback : System.Net.IPAddress.Parse(settings.Host);
            await client.ConnectAsync(ip,settings.Port,token).ConfigureAwait(false);
        }
        else await client.ConnectAsync(settings.Host, settings.Port, token).ConfigureAwait(false);
        using var stream = client.GetStream();
        if (!string.IsNullOrEmpty(password))
        {
            await SendAsync(stream, token, "AUTH", password).ConfigureAwait(false);
            if (!object.Equals(await ReadAsync(stream, token).ConfigureAwait(false), "OK")) throw new IOException("Redis AUTH 응답 오류");
        }
        if (settings.Database != 0)
        {
            await SendAsync(stream, token, "SELECT", settings.Database.ToString(CultureInfo.InvariantCulture)).ConfigureAwait(false);
            if (!object.Equals(await ReadAsync(stream, token).ConfigureAwait(false), "OK")) throw new IOException("Redis SELECT 응답 오류");
        }
        var fields = new[] { "pid", "processId", "instanceId", "instance_id", "host", "hostname", "machineName",
            "lastHeartbeatUtc", "lastSeenUtc", "updatedAtUtc", "lastHeartbeat", "updatedAt", "groupId", "channelId", "gatewayId", "instance", "role" };
        foreach (string key in settings.Keys)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                long ttl = await ReadTtlAsync(stream, key, token).ConfigureAwait(false);
                if (ttl < 0)
                {
                    result[key] = new(ttl == -2 ? "키 없음" : ttl == -1 ? "만료 없음" : "TTL 응답 오류", ttl, "-", "-", "-", "-", "서버 준비 완료 여부는 미확인");
                    continue;
                }
                // Only selected metadata fields. Never read arbitrary values or persist credentials.
                await SendAsync(stream, token, new[] { "HMGET", key }.Concat(fields).ToArray()).ConfigureAwait(false);
                if (await ReadAsync(stream, token).ConfigureAwait(false) is not List<object?> values || values.Count != fields.Length)
                    throw new IOException("Redis HMGET 응답 형식 오류");
                var metadata = fields.Zip(values, (name, value) => (name, value)).ToDictionary(x => x.name, x => x.value as string, StringComparer.Ordinal);
                string Field(params string[] names) => names.Select(n => metadata[n]).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s)) ?? "-";
                ttl = await ReadTtlAsync(stream, key, token).ConfigureAwait(false);
                if (ttl < 0) { result[key] = new(ttl == -2 ? "키 없음" : "TTL 변경", ttl, "-", "-", "-", "-", "조회 중 키 상태 변경"); continue; }
                string pid = Field("pid", "processId"), instance = Field("instanceId", "instance_id"), host = Field("host", "hostname", "machineName");
                string last = Field("lastHeartbeatUtc", "lastSeenUtc", "updatedAtUtc", "lastHeartbeat");
                if (last == "-" && long.TryParse(Field("updatedAt"), NumberStyles.Integer, CultureInfo.InvariantCulture, out long ms)
                    && ms >= 0 && ms <= 253402300799999L)
                    last = DateTimeOffset.FromUnixTimeMilliseconds(ms).ToString("O", CultureInfo.InvariantCulture);
                string detail = pid == "-" && instance == "-" && last == "-" ? "메타데이터 없음" : "메타데이터 수신 (신원·준비 완료 미확정)";
                if (last != "-" && DateTimeOffset.TryParse(last, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time))
                    detail += $" / 갱신 시각 차이 {(DateTimeOffset.UtcNow - time).TotalSeconds:F1}초 (시계 차이 가능)";
                string state = ttl <= settings.WarningTtlSeconds * 1000L ? "만료 임박" : "TTL 유효";
                result[key] = new(state, ttl, pid, instance, host, last, detail)
                { GroupId = Field("groupId"), ChannelId = Field("channelId"), GatewayId = Field("gatewayId"), LogicalInstance = Field("instance"), Role = Field("role") };
            }
            catch (RedisCommandException)
            {
                // Redis command errors consume a complete response; other keys can still be read.
                result[key] = new("키 조회 오류", null, "-", "-", "-", "-", "Redis 명령 거부 또는 Hash 형식 불일치");
            }
        }
        return new(settings, DateTimeOffset.Now, watch.Elapsed.TotalMilliseconds, result);
    }

    // Diagnostics use only the configured local Redis endpoint, never enumerate or modify keys.
    internal static async Task<DatabaseDiagnostics.Row[]> QueryDiagnosticsAsync(string host, int port, int database, int seconds, CancellationToken ct)
    {
        if (!DatabaseDiagnostics.IsLoopback(host)) throw new InvalidDataException("통합 진단 Redis 연결은 로컬 loopback만 지원합니다 (평문 RESP).");
        if (port is < 1 or > 65535 || database < 0 || seconds is < 1 or > 30) throw new InvalidDataException("Redis 연결 설정 오류");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(seconds)); var token = timeout.Token;
        var result = new List<DatabaseDiagnostics.Row>();
        using var client = new TcpClient();
        var started = Stopwatch.StartNew();
        // localhost is pinned to loopback rather than a potentially changed hosts entry.
        var address = host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ? System.Net.IPAddress.Loopback : System.Net.IPAddress.Parse(host);
        await client.ConnectAsync(address, port, token).ConfigureAwait(false);
        result.Add(new("Redis", "TCP", "통과", started.Elapsed.TotalMilliseconds.ToString("F1", CultureInfo.InvariantCulture) + " ms"));
        using var stream = client.GetStream();
        string? password = Environment.GetEnvironmentVariable("GAMETOOL_REDIS_PASSWORD");
        if (!string.IsNullOrEmpty(password))
        {
            await SendAsync(stream, token, "AUTH", password).ConfigureAwait(false);
            if (!object.Equals(await ReadAsync(stream, token).ConfigureAwait(false), "OK")) throw new IOException("Redis AUTH 응답 오류");
        }
        await SendAsync(stream, token, "PING").ConfigureAwait(false);
        if (!object.Equals(await ReadAsync(stream, token).ConfigureAwait(false), "PONG")) throw new IOException("Redis PING 응답 오류");
        result.Add(new("Redis", "PING", "통과", "PONG (연결 확인, 게임 서비스 준비 여부 미확인)"));
        if (database != 0)
        {
            await SendAsync(stream, token, "SELECT", database.ToString(CultureInfo.InvariantCulture)).ConfigureAwait(false);
            if (!object.Equals(await ReadAsync(stream, token).ConfigureAwait(false), "OK")) throw new IOException("Redis DB 선택 오류");
        }
        try
        {
            await SendAsync(stream, token, "DBSIZE").ConfigureAwait(false);
            if (await ReadAsync(stream, token).ConfigureAwait(false) is not long size) throw new IOException("Redis DBSIZE 응답 오류");
            result.Add(new("Redis", "DB " + database + " 키 수", "관측", size.ToString(CultureInfo.InvariantCulture)));
        }
        catch (RedisCommandException) { result.Add(new("Redis", "DBSIZE", "조회 불가", "ACL/명령 거부")); }
        var sections = new (string Name, string[] Fields)[]
        {
            ("server", new[] { "redis_version", "uptime_in_seconds" }),
            ("clients", new[] { "connected_clients","blocked_clients","maxclients" }),
            ("memory", new[] { "used_memory","used_memory_rss","used_memory_peak","maxmemory","maxmemory_policy","mem_fragmentation_ratio" }),
            ("stats", new[] { "instantaneous_ops_per_sec","total_connections_received","rejected_connections","expired_keys","evicted_keys","keyspace_hits","keyspace_misses" }),
            ("persistence", new[] { "loading","rdb_last_bgsave_status","aof_enabled","aof_last_write_status" })
        };
        foreach (var section in sections)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                await SendAsync(stream, token, "INFO", section.Name).ConfigureAwait(false);
                string info = await ReadAsync(stream, token).ConfigureAwait(false) as string ?? throw new IOException("Redis INFO 응답 형식 오류");
                var fields = new Dictionary<string,string>(StringComparer.Ordinal);
                foreach (var line in info.Split('\n'))
                {
                    int colon = line.IndexOf(':');
                    if (colon > 0 && section.Fields.Contains(line[..colon],StringComparer.Ordinal)) fields[line[..colon]] = line[(colon+1)..].Trim();
                }
                foreach (string field in section.Fields)
                    result.Add(new("Redis / " + section.Name,field,fields.ContainsKey(field) ? "관측" : "미지원/미확인",fields.TryGetValue(field,out var value) ? value : "—"));
            }
            catch (RedisCommandException) { result.Add(new("Redis", "INFO " + section.Name, "조회 불가", "ACL/명령 거부")); }
        }
        return result.ToArray();
    }

    private static async Task<long> ReadTtlAsync(NetworkStream stream, string key, CancellationToken ct)
    {
        await SendAsync(stream, ct, "PTTL", key).ConfigureAwait(false);
        return await ReadAsync(stream, ct).ConfigureAwait(false) is long ttl ? ttl : throw new IOException("Redis PTTL 응답 형식 오류");
    }

    private sealed class RedisCommandException : IOException { public RedisCommandException() : base("Redis 명령이 거부되었습니다 (인증/ACL/명령/키 형식 확인).") { } }

    private static async Task SendAsync(NetworkStream stream, CancellationToken ct, params string[] args)
    {
        var builder = new StringBuilder().Append('*').Append(args.Length).Append("\r\n");
        foreach (var arg in args) builder.Append('$').Append(Encoding.UTF8.GetByteCount(arg)).Append("\r\n").Append(arg).Append("\r\n");
        await stream.WriteAsync(Encoding.UTF8.GetBytes(builder.ToString()), ct).ConfigureAwait(false);
    }

    private static async Task<object?> ReadAsync(NetworkStream stream, CancellationToken ct, int depth = 0)
    {
        if (depth > 3) throw new IOException("Redis 응답 중첩 제한");
        var prefix = (char)await ReadByteAsync(stream, ct).ConfigureAwait(false);
        var line = await ReadLineAsync(stream, ct).ConfigureAwait(false);
        switch (prefix)
        {
            case '+': return line;
            case '-': throw new RedisCommandException();
            case ':': return long.Parse(line, CultureInfo.InvariantCulture);
            case '$':
                int size = int.Parse(line, CultureInfo.InvariantCulture);
                if (size == -1) return null;
                if (size < 0 || size > 65536) throw new IOException("Redis 응답 크기 제한");
                var data = new byte[size];
                await stream.ReadExactlyAsync(data, ct).ConfigureAwait(false);
                if (await ReadByteAsync(stream, ct).ConfigureAwait(false) != 13 || await ReadByteAsync(stream, ct).ConfigureAwait(false) != 10)
                    throw new IOException("Redis 응답 종료 오류");
                return Encoding.UTF8.GetString(data);
            case '*':
                int count = int.Parse(line, CultureInfo.InvariantCulture);
                if (count == -1) return null;
                if (count < 0 || count > 64) throw new IOException("Redis 배열 크기 제한");
                var items = new List<object?>();
                for (int i = 0; i < count; i++) items.Add(await ReadAsync(stream, ct, depth + 1).ConfigureAwait(false));
                return items;
            default: throw new IOException("Redis 응답 형식 오류");
        }
    }

    private static async Task<int> ReadByteAsync(NetworkStream stream, CancellationToken ct)
    {
        var b = new byte[1];
        if (await stream.ReadAsync(b, ct).ConfigureAwait(false) != 1) throw new EndOfStreamException();
        return b[0];
    }

    private static async Task<string> ReadLineAsync(NetworkStream stream, CancellationToken ct)
    {
        using var memory = new MemoryStream();
        while (true)
        {
            int b = await ReadByteAsync(stream, ct).ConfigureAwait(false);
            if (b == 13)
            {
                if (await ReadByteAsync(stream, ct).ConfigureAwait(false) != 10) throw new IOException("Redis 줄 종료 오류");
                return Encoding.UTF8.GetString(memory.ToArray());
            }
            if (memory.Length >= 65536) throw new IOException("Redis 줄 크기 제한");
            memory.WriteByte((byte)b);
        }
    }
}
