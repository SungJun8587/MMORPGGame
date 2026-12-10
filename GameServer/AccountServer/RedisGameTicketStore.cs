using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Game.Persistence;
using Game.ZoneCommon;
using StackExchange.Redis;

namespace Game.AccountServer;

internal sealed class RedisGameTicketStore : IGameTicketStore
{
    private readonly IDatabase _db;
    private readonly string _prefix;
    public RedisGameTicketStore(IDatabase db, string scope)
    {
        if (string.IsNullOrEmpty(scope) || scope.Length > 64 || scope.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-' && c != '_'))
            throw new ArgumentException("Invalid ticket scope.", nameof(scope));
        _db = db;
        _prefix = "game:auth:{tickets-" + scope + "}:";
    }
    private static string Hash(string ticket) => Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(ticket)));
    private RedisKey[] Keys(string hash) => new RedisKey[] { _prefix + "expiry", _prefix + hash };
    // All keys share a cluster slot. Redis TIME avoids application clock skew.
    private const string Issue = "local t=redis.call('TIME'); local now=t[1]*1000+math.floor(t[2]/1000); redis.call('ZREMRANGEBYSCORE',KEYS[1],'-inf',now); if redis.call('ZCARD',KEYS[1])>=8192 then return 0 end; if redis.call('EXISTS',KEYS[2])==1 then return 0 end; redis.call('ZADD',KEYS[1],now+30000,ARGV[1]); redis.call('PEXPIRE',KEYS[1],60000); redis.call('SET',KEYS[2],ARGV[2],'PX',30000,'NX'); return 1";
    private const string Consume = "local t=redis.call('TIME'); local now=t[1]*1000+math.floor(t[2]/1000); local score=redis.call('ZSCORE',KEYS[1],ARGV[1]); if not score or tonumber(score)<=now then return false end; local v=redis.call('GET',KEYS[2]); if not v then return false end; redis.call('DEL',KEYS[2]); redis.call('ZREM',KEYS[1],ARGV[1]); return v";
    public async Task<string> IssueAsync(ulong id, CancellationToken ct)
    {
        if (id == 0) return "";
        ct.ThrowIfCancellationRequested();
        string ticket = "ticket:" + Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        string hash = Hash(ticket);
        var result = await _db.ScriptEvaluateAsync(Issue, Keys(hash), new RedisValue[] { hash, id.ToString(CultureInfo.InvariantCulture) }).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return (long)result == 1 ? ticket : "";
    }
    public async Task<AuthOutcome> ConsumeAsync(string? ticket, CancellationToken ct)
    {
        if (ticket == null || ticket.Length != 71 || !ticket.StartsWith("ticket:", StringComparison.Ordinal) || !ticket.AsSpan(7).ToString().All(Uri.IsHexDigit)) return new AuthOutcome(AccountResult.InvalidToken);
        ct.ThrowIfCancellationRequested();
        string hash = Hash(ticket);
        var result = await _db.ScriptEvaluateAsync(Consume, Keys(hash), new RedisValue[] { hash }).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return !result.IsNull && ulong.TryParse((string?)result, NumberStyles.None, CultureInfo.InvariantCulture, out ulong id) && id != 0
            ? new AuthOutcome(AccountResult.Ok, id) : new AuthOutcome(AccountResult.InvalidToken);
    }
}
