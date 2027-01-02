using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Core.Util;
using Game.Persistence;
using Game.Persistence.MySql;
using Game.ZoneCommon;

if (!TopologyRuntime.TryPrepareAccount(ref args, out bool topologyPreview))
{
    Environment.ExitCode = -1;
    return;
}
if (topologyPreview) return;
if (!ServerLogging.TryInitialize("AccountServer", out bool loggingConfigured))
{
    Environment.ExitCode = -1;
    return;
}

ServerEventLogging.Start("AccountServer");
AppDomain.CurrentDomain.ProcessExit += (_, _) => ServerEventLogging.Stop();

// Prefer the source-tree AccountServer configuration when running from the repository.
// For deployed builds, use the appsettings.json copied beside the executable.
// The explicit source path avoids depending on the process working directory.
string? sourceAccountSettings = null;
var directory = new DirectoryInfo(AppContext.BaseDirectory);
while (directory is not null)
{
    string candidate = Path.Combine(directory.FullName, "AccountServer", "appsettings.json");
    if (File.Exists(candidate) && File.Exists(Path.Combine(directory.FullName, "Directory.Build.props")))
    {
        sourceAccountSettings = candidate;
        break;
    }
    directory = directory.Parent;
}
var builder = WebApplication.CreateBuilder(TopologyRuntime.Enabled ? Array.Empty<string>() : args);
if (loggingConfigured)
{
    builder.Logging.ClearProviders();
    builder.Logging.SetMinimumLevel(Microsoft.Extensions.Logging.LogLevel.Trace);
    builder.Logging.AddProvider(new ServerLogProvider());
}
if (sourceAccountSettings is not null)
    builder.Configuration.AddJsonFile(sourceAccountSettings, optional: false, reloadOnChange: false);

if (TopologyRuntime.Read("AccountServer.appsettings.json") is string resolved)
    builder.Configuration.AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(resolved)));

// Explicit certificate for the Linux development container; never fall back to a dev certificate.
if (TopologyRuntime.DockerDevelopmentEnabled)
{
    string? certificatePath = Environment.GetEnvironmentVariable("MMORPG_ACCOUNT_CERTIFICATE_PATH");
    string? certificatePassword = Environment.GetEnvironmentVariable("MMORPG_ACCOUNT_CERTIFICATE_PASSWORD");
    if (string.IsNullOrWhiteSpace(certificatePath) || !Path.IsPathFullyQualified(certificatePath) ||
        !File.Exists(certificatePath) || string.IsNullOrEmpty(certificatePassword))
        throw new InvalidOperationException("Docker AccountServer requires an explicit mounted HTTPS certificate and password.");
    builder.Configuration["Kestrel:Certificates:Default:Path"] = certificatePath;
    builder.Configuration["Kestrel:Certificates:Default:Password"] = certificatePassword;
}

string Required(string key) => builder.Configuration[key] is string value && !string.IsNullOrWhiteSpace(value) ? value : throw new InvalidOperationException($"Missing {key}");
string secret = Required("Account:AuthSecret");
string gatewayKey = Required("Account:GatewayKey");
if (secret.Length < 32 || gatewayKey.Length < 32 || secret == gatewayKey)
    throw new InvalidOperationException("Distinct secrets of at least 32 characters required.");
byte[] expected = SHA256.HashData(Encoding.UTF8.GetBytes(gatewayKey));
string connection = Required("Account:GameDB");
bool managedDatabase = await MySqlProvisioningFence.VerifyAsync(connection, "account", CancellationToken.None,
    TopologyRuntime.ManagedDatabaseNamesEnabled);
if (TopologyRuntime.ManagedDatabaseNamesEnabled && !managedDatabase)
    throw new InvalidOperationException("CFG24 requires a provisioned managed account DB.");
if (managedDatabase && !TopologyRuntime.SplitAccountEnabled)
    throw new InvalidOperationException("Managed account DB requires split topology.");

builder.WebHost.ConfigureKestrel(o =>
{
    o.Limits.MaxRequestBodySize = 4096;
    o.Limits.MaxConcurrentConnections = 1024;
    o.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(10);
});
builder.Services.AddSingleton<MySqlIdentityStore>(_ => new MySqlIdentityStore(connection));
builder.Services.AddSingleton<AccountService>(sp => new AccountService(sp.GetRequiredService<MySqlIdentityStore>(), null, new AuthTokenSigner(secret), new AccountOptions
{
    TokenTtlMs = builder.Configuration.GetValue<long>("Account:TokenTtlSec", 43200) * 1000L
}));
var app = builder.Build();
Game.AccountServer.IGameTicketStore tickets;
var routeTickets = new Dictionary<(int,int), Game.AccountServer.IGameTicketStore>();
string ticketProvider = builder.Configuration["Account:TicketProvider"] ?? "MySql";
if (ticketProvider == "Redis")
{
    var options = StackExchange.Redis.ConfigurationOptions.Parse(Required("Account:TicketRedis"));
    options.AbortOnConnectFail = true;
    options.BacklogPolicy = StackExchange.Redis.BacklogPolicy.FailFast;
    options.AsyncTimeout = 3000;
    options.ConnectTimeout = 3000;
    var redis = StackExchange.Redis.ConnectionMultiplexer.Connect(options);
    app.Lifetime.ApplicationStopped.Register(redis.Dispose);
    tickets = new Game.AccountServer.RedisGameTicketStore(redis.GetDatabase(), Required("Account:TicketScope"));
    if (TopologyRuntime.ConcurrentProcessRehearsalEnabled)
        foreach (var route in TopologyRuntime.AccountTicketRoutes)
            routeTickets.Add((route.GroupId, route.ChannelId), new Game.AccountServer.RedisGameTicketStore(redis.GetDatabase(), route.TicketScope));
}
else if (ticketProvider == "MySql") tickets = new Game.AccountServer.SharedGameTickets(connection);
else throw new InvalidOperationException("Unknown Account:TicketProvider.");
Game.AccountServer.IGameTicketStore? ResolveTickets(RemoteAuthRequest request, bool allowDefault)
{
    if (!TopologyRuntime.SplitAccountEnabled) return tickets;
    if (allowDefault && !request.GroupId.HasValue && !request.ChannelId.HasValue && !TopologyRuntime.ConcurrentProcessRehearsalEnabled)
        return tickets;
    if (request.GroupId is not int group || request.ChannelId is not int channel) return null;
    if (TopologyRuntime.ConcurrentProcessRehearsalEnabled)
        return routeTickets.TryGetValue((group, channel), out var store) ? store : null;
    return TopologyRuntime.Scope is { } scope && scope.GroupId == group && scope.ChannelId == channel ? tickets : null;
}
var directGate = new SemaphoreSlim(64);
var internalGate = new SemaphoreSlim(64);
_ = app.Services.GetRequiredService<AccountService>();
if (TopologyRuntime.SplitAccountEnabled)
    await app.Services.GetRequiredService<MySqlIdentityStore>().VerifySchemaAsync(CancellationToken.None);
app.Use(async (context, next) =>
{
    if (!context.Request.IsHttps || (context.Request.Path.StartsWithSegments("/internal") && !context.Request.Path.StartsWithSegments("/internal/world") && (!context.Request.Headers.TryGetValue("X-Gateway-Key", out var key) || key.Count != 1 || !CryptographicOperations.FixedTimeEquals(expected, SHA256.HashData(Encoding.UTF8.GetBytes(key.ToString()))))))
    {
        context.Response.StatusCode = 403;
        return;
    }
    context.Response.Headers.CacheControl = "no-store";
    await next(context);
});
async Task<AuthOutcome> Audited(string operation, AuthOutcome result)
{
    await ServerEventLogging.Auth(operation, result.Result, result.AccountId);
    return result;
}
app.MapPost("/internal/auth/{operation}", async (string operation, RemoteAuthRequest request, AccountService service, CancellationToken ct) =>
{
    var selectedTickets = ResolveTickets(request, false);
    if (selectedTickets == null)
        return Results.Json(RemoteAuthResponse.From(await Audited(operation, new AuthOutcome(AccountResult.InvalidToken))));
    if (builder.Configuration.GetValue<bool>("Account:TicketOnly") && operation != "ticket")
        return Results.Json(RemoteAuthResponse.From(await Audited(operation, new AuthOutcome(AccountResult.Disabled))));
    if (string.IsNullOrWhiteSpace(request.RemoteKey) || request.RemoteKey.Length > 128)
    { await ServerEventLogging.Auth(operation, AccountResult.InvalidName); return Results.BadRequest(); }
    if (!internalGate.Wait(0)) return Results.Json(RemoteAuthResponse.From(await Audited(operation, new AuthOutcome(AccountResult.Busy))));
    try
    {
        AuthOutcome result = operation switch
        {
        "register" => await service.RegisterAsync(request.Name, request.Password, request.RemoteKey, ct),
        "login" => await service.LoginAsync(request.Name, request.Password, request.RemoteKey, ct),
        "token" => await service.TokenLoginAsync(request.Token, request.RemoteKey, ct),
        "ticket" => await selectedTickets.ConsumeAsync(request.Token, ct),
        _ => new AuthOutcome(AccountResult.Disabled)
    };
        // A one-time ticket can outlive removal of its central account; fail closed.
        if (TopologyRuntime.SplitAccountEnabled && operation == "ticket" && result.Result == AccountResult.Ok &&
            await app.Services.GetRequiredService<MySqlIdentityStore>().GetAsync(result.AccountId, ct) == null)
            result = new AuthOutcome(AccountResult.InvalidToken);
        return Results.Json(RemoteAuthResponse.From(await Audited(operation, result)));
    }
    catch (Exception ex) when (ex is MySqlConnector.MySqlException or StackExchange.Redis.RedisException) { return Results.Json(RemoteAuthResponse.From(await Audited(operation, new AuthOutcome(AccountResult.Busy)))); }
    finally { internalGate.Release(); }
});
app.MapPost("/auth/{operation}", async (string operation, RemoteAuthRequest request, AccountService service, HttpContext context, CancellationToken ct) =>
{
    var selectedTickets = ResolveTickets(request, true);
    if (selectedTickets == null)
    { await ServerEventLogging.Auth(operation, AccountResult.InvalidToken); return Results.Json(new { Result = AccountResult.InvalidToken }); }
    if (!directGate.Wait(0)) { await ServerEventLogging.Auth(operation, AccountResult.Busy); return Results.Json(new { Result = AccountResult.Busy }); }
    try
    {
        string remote = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        AuthOutcome result = operation switch
        {
            "register" => await service.RegisterAsync(request.Name, request.Password, remote, ct),
            "login" => await service.LoginAsync(request.Name, request.Password, remote, ct),
            "token" => await service.TokenLoginAsync(request.Token, remote, ct),
            _ => new AuthOutcome(AccountResult.Disabled)
        };
        string ticket = "";
        if (result.Result == AccountResult.Ok && operation != "register")
        {
            ticket = await selectedTickets.IssueAsync(result.AccountId, ct);
            if (ticket.Length == 0) result = new AuthOutcome(AccountResult.Busy);
        }
        context.Response.Headers.CacheControl = "no-store";
        await ServerEventLogging.Auth(operation, result.Result, result.AccountId);
        return Results.Json(new { result.Result, result.AccountId, result.Token, result.ExpiresInSec, Ticket = ticket });
    }
    catch (Exception ex) when (ex is MySqlConnector.MySqlException or StackExchange.Redis.RedisException) { await ServerEventLogging.Auth(operation, AccountResult.Busy); return Results.Json(new { Result = AccountResult.Busy }); }
    finally { directGate.Release(); }
});
Game.AccountServer.RedisWorldDirectory.Map(app, builder.Configuration);
// A per-launch receipt is written only after ASP.NET Core has completed its normal shutdown.
// This confirms host shutdown, not independent database durability.
string? shutdownStatusPath = null;
for (int i = 0; i < args.Length; i++)
{
    const string option = "--shutdown-status-file";
    if (args[i].StartsWith(option + "=", StringComparison.Ordinal))
        shutdownStatusPath = args[i][(option.Length + 1)..].Trim('"');
    else if (args[i] == option && i + 1 < args.Length)
        shutdownStatusPath = args[++i];
}
string? stopRequestPath = null;
for (int i = 0; i < args.Length; i++)
{
    const string option = "--shutdown-request-file";
    if (args[i].StartsWith(option + "=", StringComparison.Ordinal))
        stopRequestPath = args[i][(option.Length + 1)..].Trim('"');
    else if (args[i] == option && i + 1 < args.Length)
        stopRequestPath = args[++i];
}
using var stopMonitorCancellation = new CancellationTokenSource();
Task? stopMonitor = null;
if (!string.IsNullOrWhiteSpace(stopRequestPath))
{
    string requestFile = Path.GetFullPath(stopRequestPath);
    if (File.Exists(requestFile)) File.Delete(requestFile);
    stopMonitor = Task.Run(async () =>
    {
        while (!stopMonitorCancellation.IsCancellationRequested)
        {
            if (File.Exists(requestFile))
            {
                try { File.Delete(requestFile); } catch (IOException) { }
                app.Lifetime.StopApplication();
                return;
            }
            try { await Task.Delay(150, stopMonitorCancellation.Token); }
            catch (OperationCanceledException) { return; }
        }
    });
}
string? startupReadyPath = null;
for (int i = 0; i < args.Length; i++)
{
    const string option = "--ready-status-file";
    if (args[i].StartsWith(option + "=", StringComparison.Ordinal))
        startupReadyPath = args[i][(option.Length + 1)..].Trim('"');
    else if (args[i] == option && i + 1 < args.Length)
        startupReadyPath = args[++i];
}
bool startupReceiptFailed = false;
var shutdownRequested = false;
var shutdownCompleted = false;
app.Lifetime.ApplicationStopping.Register(() => shutdownRequested = true);
app.Lifetime.ApplicationStopped.Register(() => shutdownCompleted = true);
Game.ServerMonitoring.ServerTtlHeartbeat? ttlHeartbeat = null;
app.Lifetime.ApplicationStarted.Register(() =>
{
    try { ttlHeartbeat = Game.ServerMonitoring.ServerTtlHeartbeat.Start("account", "01"); }
    catch (Exception ex) { Console.Error.WriteLine("[Heartbeat] Account startup: " + ex.Message); }
    if (!string.IsNullOrWhiteSpace(startupReadyPath) && !StartupReceipt.TryWrite(startupReadyPath, "account"))
    {
        startupReceiptFailed = true;
        app.Lifetime.StopApplication();
    }
});
app.Lifetime.ApplicationStopping.Register(() => ttlHeartbeat?.Dispose());
try { app.Run(); }
finally { ServerEventLogging.Stop(); }
stopMonitorCancellation.Cancel();
if (stopMonitor is not null) stopMonitor.GetAwaiter().GetResult();
if (startupReceiptFailed) Environment.ExitCode = -1;
if (!startupReceiptFailed && !string.IsNullOrWhiteSpace(shutdownStatusPath) && shutdownRequested && shutdownCompleted)
{
    try
    {
        string fullPath = Path.GetFullPath(shutdownStatusPath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        string temporary = fullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                processId = Environment.ProcessId,
                completedUtc = DateTimeOffset.UtcNow,
                exitCode = 0,
                hooks = new[] { new { name = "server-stop", outcome = "Completed", elapsedMs = 0, error = (string?)null } }
            }));
            File.Move(temporary, fullPath, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"[Shutdown] Failed to write AccountServer receipt: {ex}");
        Environment.ExitCode = 1;
    }
}
