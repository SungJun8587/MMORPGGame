using System.Net;
using System.Security.Cryptography;
using System.Text;
using StackExchange.Redis;

namespace Game.AccountServer;

internal static class RedisWorldDirectory
{
    private sealed record WorldEntry(string Id, string Host, int Port, string Database, string? ExpectedServerVersion = null, string? ExpectedClientVersion = null);
    private sealed record GatewayPulse(Guid InstanceId, int Clients, string? ZoneEndpoint, int MaxClients = 0, string? ClientHost = null, int ClientPort = 0, string? ServerDataVersion = null, string? ClientDataVersion = null, bool HasLiveZone = false);
    private sealed record GatewayRegistration(string InstanceId, int Clients, int MaxClients, string ClientHost, int ClientPort, string? ServerDataVersion = null, string? ClientDataVersion = null, string? ZoneEndpoint = null, bool HasLiveZone = false);

    private static bool IsVersion(string? value) => value is { Length: 64 } && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    private static bool ValidPolicy(WorldEntry world) =>
        (world.ExpectedServerVersion == null && world.ExpectedClientVersion == null) ||
        (IsVersion(world.ExpectedServerVersion) && IsVersion(world.ExpectedClientVersion));
    private static bool Compatible(WorldEntry world, string? server, string? client) =>
        world.ExpectedServerVersion == null || (world.ExpectedServerVersion == server && world.ExpectedClientVersion == client);

    public static void Map(WebApplication app, IConfiguration config)
    {
        if (!config.GetValue<bool>("World:Enabled")) return;
        string key = config["World:GatewayKey"] ?? "";
        string connection = config["World:Redis"] ?? "";
        var worlds = config.GetSection("World:Entries").Get<WorldEntry[]>() ?? Array.Empty<WorldEntry>();
        if (key.Length < 32 || string.IsNullOrWhiteSpace(connection) || worlds.Length == 0 || worlds.Any(w => !ValidPolicy(w)) || worlds.Any(w => string.IsNullOrWhiteSpace(w.Id) || w.Id.Length > 64 || w.Id.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-' && c != '_') || string.IsNullOrWhiteSpace(w.Host) || string.IsNullOrWhiteSpace(w.Database) || w.Port is < 1 or > 65535) || worlds.Select(w => w.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() != worlds.Length || worlds.Select(w => w.Database).Distinct(StringComparer.OrdinalIgnoreCase).Count() != worlds.Length)
            throw new InvalidOperationException("Invalid World configuration.");
        byte[] expected = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        bool Authorized(HttpContext context) => context.Request.Headers.TryGetValue("X-World-Key", out var supplied) && supplied.Count == 1 && CryptographicOperations.FixedTimeEquals(expected, SHA256.HashData(Encoding.UTF8.GetBytes(supplied.ToString())));
        var options = ConfigurationOptions.Parse(connection);
        options.AbortOnConnectFail = false;
        options.AsyncTimeout = 2000;
        options.ConnectTimeout = 2000;
        var redis = ConnectionMultiplexer.Connect(options);
        app.Lifetime.ApplicationStopped.Register(redis.Dispose);
        var db = redis.GetDatabase();
        string Prefix(string id) => "game:world:{" + id + "}:presence:";
        // A sorted set holds expiration times; a hash holds counts. Both share a cluster slot.
        const string Pulse = "local t=redis.call('TIME'); local now=t[1]*1000+math.floor(t[2]/1000); local dead=redis.call('ZRANGEBYSCORE',KEYS[1],'-inf',now); for _,v in ipairs(dead) do redis.call('HDEL',KEYS[2],v); redis.call('HDEL',KEYS[3],v); redis.call('HDEL',KEYS[4],v) end; redis.call('ZREMRANGEBYSCORE',KEYS[1],'-inf',now); if not redis.call('ZSCORE',KEYS[1],ARGV[1]) and redis.call('ZCARD',KEYS[1])>=256 then return 0 end; redis.call('ZADD',KEYS[1],now+15000,ARGV[1]); redis.call('HSET',KEYS[2],ARGV[1],ARGV[2]); redis.call('HSET',KEYS[3],ARGV[1],ARGV[3]); redis.call('HSET',KEYS[4],ARGV[1],ARGV[4]); redis.call('PEXPIRE',KEYS[4],30000); redis.call('PEXPIRE',KEYS[3],30000); redis.call('PEXPIRE',KEYS[1],30000); redis.call('PEXPIRE',KEYS[2],30000); return 1";
        RedisKey[] Keys(string id) => new RedisKey[] { Prefix(id) + "expiry", Prefix(id) + "clients", Prefix(id) + "endpoints", Prefix(id) + "registry" };
        const string ReadRegistry = "local t=redis.call('TIME'); local now=t[1]*1000+math.floor(t[2]/1000); local result={}; for _,v in ipairs(redis.call('ZRANGEBYSCORE',KEYS[1],'('..now,'+inf')) do local e=redis.call('HGET',KEYS[4],v); if not e then return redis.error_reply('missing gateway registration') end; table.insert(result,e) end; return result";
        async Task<GatewayRegistration[]> ReadCompatible(WorldEntry world)
        {
            var entries = (RedisResult[])(await db.ScriptEvaluateAsync(ReadRegistry, Keys(world.Id)))!;
            return entries.Select(e => System.Text.Json.JsonSerializer.Deserialize<GatewayRegistration>((string)e!)
                ?? throw new System.Text.Json.JsonException("null gateway registration"))
                .Where(e => Compatible(world, e.ServerDataVersion, e.ClientDataVersion)).ToArray();
        }
        app.MapGet("/worlds", () => worlds.Select(w => new { w.Id, w.Host, w.Port }));
        app.MapGet("/internal/world/{id}", (string id, HttpContext context) =>
        {
            if (!Authorized(context)) return Results.StatusCode(403);
            var world = worlds.SingleOrDefault(w => w.Id == id);
            return world is null ? Results.NotFound() : Results.Json(world);
        });
        app.MapGet("/world-status", async () =>
        {
            try
            {
                var result = new List<object>();
                foreach (var world in worlds)
                {
                    var live = await ReadCompatible(world);
                    long instances = live.Length;
                    result.Add(new { world.Id, Online = live.Any(e => e.HasLiveZone), Clients = instances > 0 ? (long?)live.Sum(e => (long)e.Clients) : null, Instances = instances });
                }
                return Results.Json(result);
            }
            catch (RedisException) { return Results.StatusCode(503); }
            catch (System.Text.Json.JsonException) { return Results.StatusCode(503); }
        });
        app.MapPost("/internal/world/{id}/pulse", async (string id, GatewayPulse pulse, HttpContext context) =>
        {
            if (!Authorized(context)) return Results.StatusCode(403);
            if (!worlds.Any(w => w.Id == id)) return Results.NotFound();
            var world = worlds.Single(w => w.Id == id);
            if ((pulse.ServerDataVersion != null && !IsVersion(pulse.ServerDataVersion)) ||
                (pulse.ClientDataVersion != null && !IsVersion(pulse.ClientDataVersion))) return Results.BadRequest();
            if (!Compatible(world, pulse.ServerDataVersion, pulse.ClientDataVersion)) return Results.StatusCode(409);
            if (pulse.InstanceId == Guid.Empty || pulse.Clients < 0) return Results.BadRequest();
            if (!string.IsNullOrEmpty(pulse.ZoneEndpoint) && (!IPEndPoint.TryParse(pulse.ZoneEndpoint, out var endpoint) || !IPAddress.IsLoopback(endpoint.Address) || endpoint.Port == 0)) return Results.BadRequest();
            if (pulse.MaxClients < 0 || pulse.ClientPort < 0 || pulse.ClientPort > 65535) return Results.BadRequest();
            string host = pulse.ClientHost ?? "";
            if (host.Length > 253 || (host.Length > 0 && (Uri.CheckHostName(host) == UriHostNameType.Unknown || pulse.ClientPort == 0 || pulse.MaxClients == 0))) return Results.BadRequest();
            var registration = new GatewayRegistration(pulse.InstanceId.ToString("N"), pulse.Clients, pulse.MaxClients, host, pulse.ClientPort, pulse.ServerDataVersion, pulse.ClientDataVersion, pulse.ZoneEndpoint, pulse.HasLiveZone);
            try
            {
                long accepted = (long)await db.ScriptEvaluateAsync(Pulse, Keys(id), new RedisValue[] { pulse.InstanceId.ToString("N"), pulse.Clients, pulse.ZoneEndpoint ?? "", System.Text.Json.JsonSerializer.Serialize(registration) });
                return accepted == 1 ? Results.NoContent() : Results.StatusCode(503);
            }
            catch (RedisException) { return Results.StatusCode(503); }
            catch (System.Text.Json.JsonException) { return Results.StatusCode(503); }
        });
        app.MapGet("/internal/world/{id}/gateways", async (string id, HttpContext context) =>
        {
            if (!Authorized(context)) return Results.StatusCode(403);
            if (!worlds.Any(w => w.Id == id)) return Results.NotFound();
            try
            {
                var world = worlds.Single(w => w.Id == id);
                if (world.ExpectedServerVersion != null)
                {
                    var live = await ReadCompatible(world);
                    return Results.Json(live.Select(e => e.ZoneEndpoint).Where(e => !string.IsNullOrEmpty(e)).Distinct().ToArray());
                }
                const string script = "local t=redis.call('TIME'); local now=t[1]*1000+math.floor(t[2]/1000); local result={}; for _,v in ipairs(redis.call('ZRANGEBYSCORE',KEYS[1],'('..now,'+inf')) do local e=redis.call('HGET',KEYS[3],v); if e and e~='' then table.insert(result,e) end end; return result";
                var entries = (RedisResult[])(await db.ScriptEvaluateAsync(script, Keys(id)))!;
                return Results.Json(entries.Select(e => (string)e!).Distinct().ToArray());
            }
            catch (RedisException) { return Results.StatusCode(503); }
            catch (System.Text.Json.JsonException) { return Results.StatusCode(503); }
        });
        // Public discovery is opt-in and only advertises the configured World endpoint.
        // It never issues credentials or exposes internal registry/Zone addresses.
        if (config.GetValue<bool>("World:PublicDiscoveryEnabled"))
        {
            app.MapGet("/worlds/{id}/gateway", async (string id, HttpContext context) =>
            {
                context.Response.Headers.CacheControl = "no-store";
                if (!context.Request.IsHttps) return Results.StatusCode(403);
                var world = worlds.SingleOrDefault(w => w.Id == id);
                if (world is null) return Results.NotFound();
                if (!IsVersion(world.ExpectedClientVersion) || !IsVersion(world.ExpectedServerVersion))
                    return Results.StatusCode(503);
                if (!context.Request.Query.TryGetValue("clientVersion", out var version) ||
                    version.Count != 1 || !IsVersion(version.ToString())) return Results.BadRequest();
                if (version.ToString() != world.ExpectedClientVersion) return Results.StatusCode(409);
                try
                {
                    var candidate = (await ReadCompatible(world))
                        .Where(e => e.HasLiveZone && e.MaxClients > 0 && e.Clients >= 0 &&
                            e.Clients < e.MaxClients && e.ClientPort == world.Port &&
                            string.Equals(e.ClientHost, world.Host, StringComparison.OrdinalIgnoreCase))
                        .OrderBy(e => (double)e.Clients / e.MaxClients)
                        .ThenBy(e => e.InstanceId, StringComparer.Ordinal).FirstOrDefault();
                    if (candidate is null) return Results.StatusCode(503);
                    return Results.Json(new { world.Id, world.Host, world.Port, ClientDataVersion = world.ExpectedClientVersion });
                }
                catch (RedisException) { return Results.StatusCode(503); }
                catch (System.Text.Json.JsonException) { return Results.StatusCode(503); }
            });
        }
        // Advisory selection only: does not reserve a session or authorize a login.
        app.MapGet("/internal/world/{id}/gateway-selection", async (string id, HttpContext context) =>
        {
            if (!Authorized(context)) return Results.StatusCode(403);
            if (!worlds.Any(w => w.Id == id)) return Results.NotFound();
            try
            {
                var candidates = (await ReadCompatible(worlds.Single(w => w.Id == id)))
                    .Where(e => e.HasLiveZone && e.MaxClients > 0 && e.Clients >= 0 && e.Clients < e.MaxClients && e.ClientPort > 0 && !string.IsNullOrEmpty(e.ClientHost))
                    .OrderBy(e => (double)e.Clients / e.MaxClients).ThenBy(e => e.Clients).ThenBy(e => e.InstanceId, StringComparer.Ordinal).ToArray();
                return candidates.Length == 0 ? Results.StatusCode(503) : Results.Json(new { candidates[0].InstanceId, candidates[0].Clients, candidates[0].MaxClients, candidates[0].ClientHost, candidates[0].ClientPort });
            }
            catch (RedisException) { return Results.StatusCode(503); }
            catch (System.Text.Json.JsonException) { return Results.StatusCode(503); }
        });
        app.MapDelete("/internal/world/{id}/presence/{instance:guid}", async (string id, Guid instance, HttpContext context) =>
        {
            if (!Authorized(context)) return Results.StatusCode(403);
            if (!worlds.Any(w => w.Id == id)) return Results.NotFound();
            try
            {
                await db.ScriptEvaluateAsync("redis.call('ZREM',KEYS[1],ARGV[1]); redis.call('HDEL',KEYS[2],ARGV[1]); redis.call('HDEL',KEYS[3],ARGV[1]); redis.call('HDEL',KEYS[4],ARGV[1]); return 1", Keys(id), new RedisValue[] { instance.ToString("N") });
                return Results.NoContent();
            }
            catch (RedisException) { return Results.StatusCode(503); }
            catch (System.Text.Json.JsonException) { return Results.StatusCode(503); }
        });
    }
}
