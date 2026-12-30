using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using StackExchange.Redis;

namespace Game.ServerMonitoring;

/// <summary>Redis TTL heartbeat. Ownership token prevents an old instance from deleting a replacement.</summary>
public sealed class ServerTtlHeartbeat : IDisposable
{
    private const string UpdateScript = "local owner=redis.call('HGET',KEYS[1],'instanceId'); if owner and owner~=ARGV[1] then return 0 end; redis.call('HSET',KEYS[1],'instanceId',ARGV[1],'pid',ARGV[2],'startedAt',ARGV[3],'updatedAt',ARGV[4],'role',ARGV[5],'groupId',ARGV[7],'channelId',ARGV[8],'gatewayId',ARGV[9],'instance',ARGV[10]); redis.call('EXPIRE',KEYS[1],ARGV[6]); return 1";
    private const string DeleteScript = "if redis.call('HGET',KEYS[1],'instanceId')==ARGV[1] then return redis.call('DEL',KEYS[1]) else return 0 end";
    private readonly string _groupId, _channelId, _gatewayId, _instance;
    private readonly string _key, _role, _token = Guid.NewGuid().ToString("N");
    private readonly string _startedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString();
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;
    private readonly string _connection;
    private readonly int _ttl, _interval;
    private ConnectionMultiplexer? _mux;
    private int _disposed;

    private ServerTtlHeartbeat(string key, string role, string connection, int ttl, int interval,
        string instance, string groupId, string channelId, string gatewayId)
    {
        _groupId=groupId; _channelId=channelId; _gatewayId=gatewayId; _instance=instance;
        _key=key; _role=role; _connection=connection; _ttl=ttl; _interval=interval;
        _loop=Task.Run(RunAsync);
    }

    /// <summary>Reads Config/ServerHeartbeat.json (or SERVER_HEARTBEAT_CONFIG), optional Redis connection override SERVER_HEARTBEAT_REDIS.</summary>
    public static ServerTtlHeartbeat? Start(string role, string instance="01")
    {
        string path=Environment.GetEnvironmentVariable("SERVER_HEARTBEAT_CONFIG") ?? ResolveHeartbeatConfigPath();
        string? topology = null;
#if CONFIG_TOPOLOGY
        topology = global::Game.ZoneCommon.TopologyRuntime.Read("ServerHeartbeat.json");
#endif
        if (topology == null && !File.Exists(path)) { Console.Error.WriteLine("[Heartbeat] Config missing: " + path); return null; }
        using var doc=JsonDocument.Parse(topology ?? File.ReadAllText(path));
        var config=doc.RootElement;
        if (config.TryGetProperty("Enabled",out var enabled) && !enabled.GetBoolean()) return null;
        string connection=(topology == null ? Environment.GetEnvironmentVariable("SERVER_HEARTBEAT_REDIS") : null) ?? config.GetProperty("RedisConnection").GetString() ?? "";
        int ttl=config.TryGetProperty("TtlSeconds",out var t)?t.GetInt32():15;
        int interval=config.TryGetProperty("IntervalSeconds",out var i)?i.GetInt32():5;
        if (string.IsNullOrWhiteSpace(connection) || interval<1 || ttl<=interval) throw new InvalidOperationException("Invalid Redis heartbeat settings");
        string groupId = "", channelId = "", gatewayId = "";
#if CONFIG_TOPOLOGY
        if (role != "account" && global::Game.ZoneCommon.TopologyRuntime.Scope is { } scope)
        {
            groupId = scope.GroupId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            channelId = scope.ChannelId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            gatewayId = scope.GatewayId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
#endif
        return new ServerTtlHeartbeat("server:"+role+":"+instance,role,connection,ttl,interval,
            instance,groupId,channelId,gatewayId);
    }

    private static string ResolveHeartbeatConfigPath()
    {
        for (DirectoryInfo? dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            if (Directory.Exists(Path.Combine(dir.FullName, "GatewayServer")) &&
                Directory.Exists(Path.Combine(dir.FullName, "ZoneServer")))
                return Path.Combine(dir.FullName, "Config", "ServerHeartbeat.json");
        return Path.Combine(AppContext.BaseDirectory, "Config", "ServerHeartbeat.json");
    }

    private async Task RunAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                if (_mux==null || !_mux.IsConnected)
                {
                    _mux?.Dispose();
                    var options=ConfigurationOptions.Parse(_connection);
                    options.AbortOnConnectFail=true; options.ConnectTimeout=2000; options.AsyncTimeout=2000;
                    _mux=await ConnectionMultiplexer.ConnectAsync(options).ConfigureAwait(false);
                }
                var db=_mux.GetDatabase();
                var result=await db.ScriptEvaluateAsync(UpdateScript,new RedisKey[]{_key},new RedisValue[]{_token,Environment.ProcessId.ToString(),_startedAt,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(),_role,_ttl.ToString(),_groupId,_channelId,_gatewayId,_instance}).ConfigureAwait(false);
                if ((long)result==0) Console.Error.WriteLine("[Heartbeat] Key owned by another instance: "+_key);
            }
            catch(Exception ex) { Console.Error.WriteLine("[Heartbeat] "+_key+": "+ex.Message); }
            try { await Task.Delay(TimeSpan.FromSeconds(_interval),_stop.Token).ConfigureAwait(false); }
            catch(OperationCanceledException) { break; }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed,1)!=0) return;
        _stop.Cancel();
        try { _loop.Wait(TimeSpan.FromSeconds(3)); } catch(AggregateException) { }
        try { if (_mux?.IsConnected==true) _mux.GetDatabase().ScriptEvaluate(DeleteScript,new RedisKey[]{_key},new RedisValue[]{_token}); }
        catch(Exception ex) { Console.Error.WriteLine("[Heartbeat] Cleanup: "+ex.Message); }
        finally { _mux?.Dispose(); _stop.Dispose(); }
    }
}
