// GatewayAccounts.cs : Gateway 의 계정 인증 처리(가입/비밀번호 로그인/토큰 로그인/캐릭터 목록·만들기).
// 규칙은 Game.Persistence.AccountService 가 갖고, 여기는 패킷을 읽고 결과를 보내는 일만 한다. 비밀번호 해시는 느리므로 모두 작업 스레드에서 돈다.
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Core.Util;
using Game.Generated;
using Game.Persistence;
using Game.ZoneCommon;

namespace Game.GatewayServer;

public sealed partial class GatewayServerMain
{
    private readonly object _accountSessionLock = new object();
    private readonly Dictionary<ulong, GatewayClientSession> _accountSessions = new Dictionary<ulong, GatewayClientSession>();
    private int _accountClaimInFlight;
    private bool _singleAccountSession;
    private bool _retainExposedClaims;
    private readonly HashSet<GatewayClientSession> _exposedClaims = new();
    private sealed record OwnedClaim(OwnedSessionBinding Binding, ulong AccountId, Guid Owner, bool Disconnected, bool FinalCommitted);
    private readonly Dictionary<GatewayClientSession, OwnedClaim> _ownedClaims = new();

    private bool BindOwnedClaim(GatewayClientSession client, OwnedSessionBinding binding)
    {
        lock (_accountSessionLock)
        {
            if (!_exposedClaims.Contains(client) || !_worldClaimOwners.TryGetValue(client, out Guid owner)) return false;
            _ownedClaims[client] = new(binding, client.AccountId, owner, false, false);
            return true;
        }
    }

    private void ConfirmOwnedClaimFinal(OwnedSessionBinding binding)
    {
        var client = binding.AccountClient;
        if (client == null) return;
        OwnedClaim? release = null;
        lock (_accountSessionLock)
        {
            if (!_ownedClaims.TryGetValue(client, out var claim) || !ReferenceEquals(claim.Binding, binding)) return;
            if (claim.Disconnected) { _ownedClaims.Remove(client); release = claim; }
            else _ownedClaims[client] = claim with { FinalCommitted = true };
        }
        if (release != null) QueueOwnedClaimRelease(release);
    }

    // Shutdown checks local unresolved claims in addition to durable recovery inventory.
    // Never infer a final commit from disconnect, process exit, or expiry.
    private bool HasUnretiredAccountClaims()
    {
        lock (_accountSessionLock)
            return _worldClaimOwners.Count != 0 || _exposedClaims.Count != 0 || _ownedClaims.Count != 0;
    }

    private void QueueOwnedClaimRelease(OwnedClaim claim)
    {
        QueueAccountRelease(claim.AccountId, claim.Owner);
    }

    // Called under ZoneLock before any state or admission packet is sent.
    private bool MarkAccountExposure(GatewayClientSession client)
    {
        if (TopologyRuntime.GroupClaimDiagnosticEnabled) return false; // Claim-only diagnostics: never expose game state.
        if (!_retainExposedClaims) return true;
        lock (_accountSessionLock)
        {
            if (!_worldClaimOwners.TryGetValue(client, out var claimOwner) ||
                _worldAccountClaims == null || !_worldAccountClaims.IsAdmissionValid(client.AccountId, claimOwner)) return false;
            _ownedClaims.Remove(client); // a new exposure invalidates earlier final evidence
            _exposedClaims.Add(client);
            return true;
        }
    }
    private WorldAccountClaims? _worldAccountClaims;
    private readonly Dictionary<GatewayClientSession, Guid> _worldClaimOwners = new();
    private IAccountStore? _accountStore;
    private ICharacterStore? _groupCharacterStore;
    private RemoteAccountClient? _remoteAccount;
    private CancellationTokenSource _accountCts = new CancellationTokenSource();

    /// <summary>계정 인증을 켰으면 서비스를 만든다. 비밀(AuthSecret)이 없거나 짧으면 시작하지 않는다(서명이 약한 토큰으로 열어 두는 것보다 낫다).</summary>
    private bool OpenAccounts(GatewayOptions options)
    {
        _accountCts = new CancellationTokenSource();
        _singleAccountSession = options.ProductionMode || _recoveryIntegrationMode || options.SingleAccountSession || global::Game.Configuration.FeatureJson.Flag("GatewayServer.Features.json", "Session.SingleAccountSession");
        bool redisClaims = global::Game.Configuration.FeatureJson.Flag("GatewayServer.Features.json", "World.EnableRedisAccountClaims");
        _worldAccountClaims = null;
        _retainExposedClaims = global::Game.Configuration.FeatureJson.Flag("GatewayServer.Features.json", "World.RetainExposedClaims");
        if (_retainExposedClaims && !global::Game.Configuration.FeatureJson.Flag("GatewayServer.Features.json", "World.EnableAccountClaims")) return false;
        if (redisClaims && !global::Game.Configuration.FeatureJson.Flag("GatewayServer.Features.json", "World.EnableAccountClaims")) return false;
        if (global::Game.Configuration.FeatureJson.Flag("GatewayServer.Features.json", "World.EnableAccountClaims"))
        {
#if USE_MYSQL
            if (!options.RequireAccountAuth || (!options.ProductionMode && !_recoveryIntegrationMode) || string.IsNullOrWhiteSpace(options.MySqlConnectionString)) return false;
            RedisAccountSessionManager? redis = null;
            if (redisClaims)
            {
                string? world = global::Game.Configuration.FeatureJson.Text("GatewayServer.Features.json", "World.Id");
                string? startupWorld = global::Game.Configuration.FeatureJson.Text("GatewayServer.Features.json", "StartupGuard.WorldId");
                if (_redisStartupGuard == null || !uint.TryParse(world, out uint id) || id == 0 ||
                    world != id.ToString(System.Globalization.CultureInfo.InvariantCulture) || world != startupWorld ||
                    string.IsNullOrEmpty(global::Game.Configuration.FeatureJson.Text("GatewayServer.Features.json", "World.Endpoint"))) return false;
                redis = new RedisAccountSessionManager(_redisStartupGuard.Redis, id, _redisStartupGuard.ShutdownToken);
            }
            _worldAccountClaims = new WorldAccountClaims(options.MySqlConnectionString, redis);
#else
            return false;
#endif
        }
        if (TopologyRuntime.GroupClaimDiagnosticEnabled)
        {
            // Same group DB and Redis owner key as the existing world claim protocol.
            // Do not enable this in live gameplay before exact final-save recovery is available.
#if USE_MYSQL
            var scope = TopologyRuntime.Scope;
            if (!TopologyRuntime.SplitAccountEnabled || scope == null || _redisStartupGuard == null ||
                !options.RequireAccountAuth || !_singleAccountSession || _worldAccountClaims != null ||
                options.ProductionMode || _recoveryIntegrationMode) return false;
            _retainExposedClaims = true;
            _worldAccountClaims = new WorldAccountClaims(options.MySqlConnectionString,
                new RedisAccountSessionManager(_redisStartupGuard.Redis, checked((uint)scope.GroupId), _redisStartupGuard.ShutdownToken));
#else
            return false;
#endif
        }
        if (!ConfigureAccountRecovery(options)) return false;
        if (!options.RequireAccountAuth)
            return !global::Game.Configuration.FeatureJson.Flag("GatewayServer.Features.json", "Account.TicketOnly");
        string endpoint = global::Game.Configuration.FeatureJson.Text("GatewayServer.Features.json", "Account.Endpoint") ?? "";
        string key = global::Game.Configuration.FeatureJson.Text("GatewayServer.Features.json", "Account.GatewayKey") ?? "";
        if (endpoint.Length != 0 || key.Length != 0)
        {
            if (!Uri.TryCreate(endpoint, UriKind.Absolute, out Uri? uri) || uri.Scheme != Uri.UriSchemeHttps || uri.AbsolutePath != "/" || uri.Query.Length != 0 || uri.Fragment.Length != 0 || uri.UserInfo.Length != 0 || key.Length < 32 || string.IsNullOrWhiteSpace(options.MySqlConnectionString))
            {
                LogManager.Error("Invalid remote account configuration.");
                return false;
            }
            _remoteAccount = new RemoteAccountClient(uri, key);
        }
        if (_remoteAccount == null && global::Game.Configuration.FeatureJson.Flag("GatewayServer.Features.json", "Account.TicketOnly")) return false;
        if (_remoteAccount == null && options.AuthSecret.Length < 16)
        {
            LogManager.Error("[GatewayServerMain] RequireAccountAuth needs AuthSecret of at least 16 characters.");
            return false;
        }
        if (TopologyRuntime.SplitAccountEnabled && _groupCharacterStore == null)
            return false;
        if (_groupCharacterStore != null)
        {
            if (_remoteAccount == null || !_singleAccountSession ||
                !global::Game.Configuration.FeatureJson.Flag("GatewayServer.Features.json", "Account.TicketOnly"))
                return false;
            HashSet<uint>? groupHeroes = LoadHeroIds(options.GameDataDir);
            _accounts = new AccountService(null, _groupCharacterStore,
                new AuthTokenSigner(Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32))), new AccountOptions
            {
                MaxCharactersPerAccount = options.MaxCharactersPerAccount,
                TokenTtlMs = options.AuthTokenTtlSec * 1000L,
                IsValidHero = groupHeroes == null ? null : (id => groupHeroes.Contains(id))
            });
            return true;
        }
        IAccountStore? store = options.AccountStore ?? _accountStore;
        if (store == null)
        {
            LogManager.Warning("[GatewayServerMain] RequireAccountAuth without a database: accounts are kept in memory only and vanish when the Gateway stops.");
            store = new InMemoryAccountStore();
        }
        _accountStore = store;
        HashSet<uint>? heroes = LoadHeroIds(options.GameDataDir);
        _accounts = new AccountService(store, new AuthTokenSigner(_remoteAccount == null ? options.AuthSecret : Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32))), new AccountOptions
        {
            PasswordIterations = options.PasswordIterations,
            MaxCharactersPerAccount = options.MaxCharactersPerAccount,
            TokenTtlMs = options.AuthTokenTtlSec * 1000L,
            IsValidHero = heroes == null ? null : (id => heroes.Contains(id)),
        });
        return true;
    }

    /// <summary>GameData/Hero.json 의 영웅 ID 목록. 폴더나 파일이 없거나 읽을 수 없으면 null(거르지 않는다).</summary>
    private static HashSet<uint>? LoadHeroIds(string dir)
    {
        if (string.IsNullOrEmpty(dir))
            return null;
        string path = Path.Combine(dir, "Hero.json");
        if (!File.Exists(path))
        {
            LogManager.Warning("[GatewayServerMain] {0} not found: hero ids are not checked when creating characters.", path);
            return null;
        }
        // 존 서버(GameDataLoader)와 같은 로더/행 클래스로 읽는다: 같은 파일을 두 곳이 서로 다르게 해석하지 않는다.
        if (!JsonTableLoader.TryLoadFile(path, out HeroTable? table, out string error))
        {
            LogManager.Warning("[GatewayServerMain] reading {0} failed ({1}): hero ids are not checked.", path, error);
            return null;
        }
        HashSet<uint> ids = new HashSet<uint>();
        foreach (HeroRow row in table!.Hero)
            ids.Add(row.Id);
        return ids.Count == 0 ? null : ids;
    }

    private static string RemoteKey(GatewayClientSession c) => c.RemoteKey;

    private bool HandleAccountPacket(GatewayClientSession client, ushort type, ReadOnlySpan<byte> packet)
    {
        AccountService? svc = _accounts;
        RemoteAccountClient? remoteAccount = _remoteAccount;
        switch (type)
        {
            case AccountPacketType.RegisterReq:
            case AccountPacketType.LoginReq:
            {
                if (!GwAccountCredentials.TryRead(packet, out GwAccountCredentials cred)) return false;
                if (client.AccountId != 0)
                {
                    client.SendPacket(new GwAuthRes { Result = AccountResult.AlreadyAuthenticated });
                    return true;
                }
                if (remoteAccount != null && global::Game.Configuration.FeatureJson.Flag("GatewayServer.Features.json", "Account.TicketOnly"))
                {
                    client.SendPacket(new GwAuthRes { Result = AccountResult.Disabled });
                    return true;
                }
                if (!BeginAccountOp(client, svc)) return true;
                bool register = type == AccountPacketType.RegisterReq;
                string remote = RemoteKey(client);
                RunAccountOp(client, async op =>
                {
                    AuthOutcome r = remoteAccount != null ? await remoteAccount.AuthenticateAsync(register ? "register" : "login", new RemoteAuthRequest(cred.Name, cred.Password, null, remote), _accountCts.Token).ConfigureAwait(false) : register ? await svc!.RegisterAsync(cred.Name, cred.Password, remote, _accountCts.Token).ConfigureAwait(false)
                                             : await svc!.LoginAsync(cred.Name, cred.Password, remote, _accountCts.Token).ConfigureAwait(false);
                    if (remoteAccount == null) await ServerEventLogging.Auth(register ? "register" : "login", r.Result, r.AccountId, client.ClientSessionId);
                    // 가입은 로그인 상태를 바꾸지 않는다(가입 뒤 로그인 요청을 따로 보낸다): 비밀번호를 두 번 검증하는 일이 없고 규칙이 단순하다.
                    await CompleteAuth(op, r, !register).ConfigureAwait(false);
                });
                return true;
            }
            case AccountPacketType.TokenLoginReq:
            {
                if (!GwTokenLoginReq.TryRead(packet, out GwTokenLoginReq req)) return false;
                if (client.AccountId != 0)
                {
                    client.SendPacket(new GwAuthRes { Result = AccountResult.AlreadyAuthenticated });
                    return true;
                }
                bool ticket = req.Token.StartsWith("ticket:", StringComparison.Ordinal);
                if (global::Game.Configuration.FeatureJson.Flag("GatewayServer.Features.json", "Account.TicketOnly") && (!ticket || remoteAccount == null))
                {
                    client.SendPacket(new GwAuthRes { Result = AccountResult.Disabled });
                    return true;
                }
                if (!BeginAccountOp(client, svc)) return true;
                string remote = RemoteKey(client);
                RunAccountOp(client, async op =>
                {
                    AuthOutcome result = remoteAccount != null
                        ? await remoteAccount.AuthenticateAsync(ticket ? "ticket" : "token", new RemoteAuthRequest(null, null, req.Token, remote), _accountCts.Token).ConfigureAwait(false)
                        : await svc!.TokenLoginAsync(req.Token, remote, _accountCts.Token).ConfigureAwait(false);
                    if (remoteAccount == null) await ServerEventLogging.Auth("token", result.Result, result.AccountId, client.ClientSessionId);
                    await CompleteAuth(op, result, true).ConfigureAwait(false);
                });
                return true;
            }
            case AccountPacketType.CharListReq:
            {
                if (packet.Length != GwCharListReq.Size) return false;
                if (!BeginAccountOp(client, svc)) return true;
                RunAccountOp(client, async op =>
                {
                    ulong acc = client.AccountId;
                    if (acc == 0) { op.Reply(new GwCharListRes { Result = AccountResult.NotAuthenticated }); return; }
                    var (result, chars) = await svc!.ListCharactersAsync(acc, _accountCts.Token).ConfigureAwait(false);
                    op.Reply(new GwCharListRes { Result = result, Chars = ToEntries(chars) });
                });
                return true;
            }
            case AccountPacketType.CharCreateReq:
            {
                if (!GwCharCreateReq.TryRead(packet, out GwCharCreateReq req)) return false;
                if (!BeginAccountOp(client, svc)) return true;
                RunAccountOp(client, async op =>
                {
                    ulong acc = client.AccountId;
                    if (acc == 0) { op.Reply(new GwCharCreateRes { Result = AccountResult.NotAuthenticated }); return; }
                    CreateCharacterOutcome r = await svc!.CreateCharacterAsync(acc, req.Name, req.HeroId, _accountCts.Token).ConfigureAwait(false);
                    GwCharCreateRes res = new GwCharCreateRes { Result = r.Result };
                    if (r.Character != null)
                        res.Char = ToEntry(r.Character);
                    op.Reply(res);
                });
                return true;
            }
            default:
                return false;      // 응답 패킷을 클라이언트가 보냈다
        }
    }

    /// <summary>계정 요청을 시작해도 되는지 본다. 안 되면 거절 응답을 보내고 false(연결은 유지).</summary>
    private static bool BeginAccountOp(GatewayClientSession client, AccountService? svc)
    {
        if (svc == null) { client.SendPacket(new GwAuthRes { Result = AccountResult.Disabled }); return false; }
        if (!client.TryBeginAccountOp()) { client.SendPacket(new GwAuthRes { Result = AccountResult.Busy }); return false; }
        return true;
    }

    /// <summary>
    /// 계정 요청 하나의 "처리 중" 표시를 푸는 범위. 응답을 보내기 전에 표시를 풀어야 한다: 응답을 받은 클라이언트가 곧바로 다음 요청을 보내도
    /// 아직 안 풀린 표시 때문에 Busy 로 거절되지 않는다. 풀기는 요청당 한 번만 한다(늦은 풀기가 다음 요청의 표시를 지우지 않게).
    /// </summary>
    private sealed class AccountOp
    {
        private readonly GatewayClientSession _client;
        private int _released;

        public AccountOp(GatewayClientSession client) { _client = client; }

        public GatewayClientSession Client => _client;

        public void Release()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
                _client.EndAccountOp();
        }

        /// <summary>표시를 풀고 응답을 보낸다.</summary>
        public void Reply<T>(in T packet) where T : struct, IPacket
        {
            Release();
            _client.SendPacket(packet);
        }
    }

    private static void RunAccountOp(GatewayClientSession client, Func<AccountOp, Task> work)
    {
        AccountOp op = new AccountOp(client);
        _ = Task.Run(async () =>
        {
            try { await work(op).ConfigureAwait(false); }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                LogManager.Error("[GatewayServerMain] account request failed: {0}", e.GetType().Name);
                op.Reply(new GwAuthRes { Result = AccountResult.ServerError });
            }
            catch (OperationCanceledException) { }
            finally { op.Release(); }
        });
    }

    /// <summary>가입/로그인 응답을 보내고, 로그인 성공이면 세션에 계정을 묶는다.</summary>
    private async Task CompleteAuth(AccountOp op, AuthOutcome r, bool bindsSession)
    {
        GatewayClientSession client = op.Client;
        AccountResult result = r.Result;
        if (result == AccountResult.Ok && bindsSession)
        {
            Guid claim = Guid.NewGuid();
            WorldAccountClaims? claims = _worldAccountClaims;
            bool acquired = false;
            bool bound = false;
            Interlocked.Increment(ref _accountClaimInFlight);
            try
            {
                if (Volatile.Read(ref _stopping) != 0) result = AccountResult.Busy;
                else if (r.AccountId == 0) result = AccountResult.ServerError;
                else if (client.AccountId != 0) result = AccountResult.AlreadyAuthenticated;
                else if (claims != null && (_pendingAccountReleases.Count >= AccountReleaseHighWater || !(acquired = await claims.TryClaimAsync(r.AccountId, claim).ConfigureAwait(false)))) result = AccountResult.Busy;
                if (result == AccountResult.Ok)
                {
                    lock (_accountSessionLock)
                    {
                        if (Volatile.Read(ref _stopping) != 0 || !client.IsConnected || !_clients.TryGetValue(client.ClientSessionId, out GatewayClientSession? current) || !ReferenceEquals(current, client)) return;
                        if (acquired && (claims == null || !claims.IsAdmissionValid(r.AccountId, claim))) result = AccountResult.Busy;
                        else if (_singleAccountSession && _accountSessions.TryGetValue(r.AccountId, out GatewayClientSession? owner) && !ReferenceEquals(owner, client)) result = AccountResult.Busy;
                        else
                        {
                            if (_singleAccountSession) _accountSessions[r.AccountId] = client;
                            if (acquired) _worldClaimOwners.Add(client, claim);
                            client.SetAccount(r.AccountId);
                            bound = true;
                            client.AuditConnected();
                        }
                    }
                }
            }
            finally
            {
                try { if (acquired && !bound) QueueAccountRelease(r.AccountId, claim); }
                finally { Interlocked.Decrement(ref _accountClaimInFlight); }
            }
        }
        op.Reply(new GwAuthRes { Result = result, AccountId = result == AccountResult.Ok ? r.AccountId : 0, ExpiresInSec = result == AccountResult.Ok ? r.ExpiresInSec : 0, Token = result == AccountResult.Ok ? r.Token : "" });
    }

    private void ReleaseAccountSession(GatewayClientSession client)
    {
        ulong accountId;
        Guid claim;
        lock (_accountSessionLock)
        {
            accountId = client.AccountId;
            if (_accountSessions.TryGetValue(accountId, out var owner) && ReferenceEquals(owner, client)) _accountSessions.Remove(accountId);
            if (!_worldClaimOwners.Remove(client, out claim)) return;
            if (_exposedClaims.Remove(client))
            {
                if (_ownedClaims.TryGetValue(client, out var owned) && owned.Owner == claim && owned.AccountId == accountId)
                {
                    if (owned.FinalCommitted)
                    {
                        _ownedClaims.Remove(client);
                        QueueOwnedClaimRelease(owned);
                    }
                    else _ownedClaims[client] = owned with { Disconnected = true };
                    return;
                }
                // No durable final receipt for the live legacy admission path.
                // Keep the SQL claim and Redis supervisor until process shutdown.
                LogManager.Warning("[WorldAccountClaims] exposed account retained for recovery. account={0}, owner={1}", accountId, claim.ToString("N"));
                return;
            }
        }
        QueueAccountRelease(accountId, claim);
    }

    /// <summary>자기 캐릭터인지 확인한 뒤 로그인을 마친다. 확인은 DB 를 읽으므로 패킷 처리 스레드를 막지 않게 작업 스레드에서 한다.</summary>
    private void AuthenticateThenLogin(GatewayClientSession client, ulong charId)
    {
        AccountService svc = _accounts!;
        ulong acc = client.AccountId;
        // 가입/로그인과 같은 busy 가드를 쓴다. 겹친 로그인 요청마다 DB 조회를 돌리지 않고, 계정 요청과 로그인이 서로 겹치지도 않는다.
        if (!client.TryBeginAccountOp())
        {
            SendLoginRes(client, GatewayResult.AlreadyLoggedIn);
            return;
        }
        AccountOp op = new AccountOp(client);
        _ = Task.Run(async () =>
        {
            CharacterInfo? ch = null;
            bool failed = false;
            try { ch = await svc.GetCharacterAsync(acc, charId, _accountCts.Token).ConfigureAwait(false); }
            catch (Exception e)
            {
                if (e is not OperationCanceledException)
                    LogManager.Error("[GatewayServerMain] character ownership check failed: {0}", e.GetType().Name);
                failed = true;
            }
            finally { op.Release(); }       // 응답(FinishLogin/SendLoginRes)보다 먼저 푼다(AccountOp 설명 참고)

            if (failed)
                SendLoginRes(client, GatewayResult.ZoneError);       // 저장소 오류: 소유를 확인하지 못했으니 입장시키지 않는다
            else
                FinishLogin(client, charId, ch != null, ch?.HeroId ?? 0, ch?.Name);
        });
    }

    private static GwCharEntry ToEntry(CharacterInfo c) => new GwCharEntry { CharId = c.CharId, HeroId = c.HeroId, Level = c.Level, Name = c.Name };

    private static GwCharEntry[] ToEntries(IReadOnlyList<CharacterInfo> chars)
    {
        int n = Math.Min(chars.Count, AccountLimits.MaxListed);
        GwCharEntry[] r = new GwCharEntry[n];
        for (int i = 0; i < n; ++i)
            r[i] = ToEntry(chars[i]);
        return r;
    }
}
