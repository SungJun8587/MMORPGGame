using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Core.EventLog;
using Core.Util;

namespace Game.ZoneCommon;

/// <summary>Best-effort server event bridge. Never changes authentication or game-state outcomes.</summary>
public static class ServerEventLogging
{
    private static EventFileWriter? _writer;
    private static int _gameplayEnabled;
    private static int _saveReasonEnabled;
    public static bool SaveReasonEnabled => GameplayEnabled && Volatile.Read(ref _saveReasonEnabled) != 0;
    public static bool GameplayEnabled => Volatile.Read(ref _gameplayEnabled) != 0 && Volatile.Read(ref _writer) != null;
    private static long _failed;
    private static long _nextConsoleReport;
    public static long FailedEvents => Interlocked.Read(ref _failed);

    internal static EventLogOptions? Read(JsonObject defaults, string role)
    {
        try
        {
            var global = defaults["EventLogging"];
            var local = (defaults[role] as JsonObject)?["EventLogging"];
            if (global == null && local == null) return null;
            var merged = global == null ? new JsonObject() : (JsonObject)global.DeepClone();
            if (local != null)
                foreach (var pair in local.AsObject()) merged[pair.Key] = pair.Value?.DeepClone();
            using var doc = JsonDocument.Parse(new JsonObject { ["EventLogging"] = merged }.ToJsonString());
            var options = EventLogOptions.Read(doc.RootElement);
            options.Validate();
            return options;
        }
        catch (Exception ex)
        {
            Report("invalid settings: " + ex.GetType().Name);
            return null;
        }
    }

    public static void Start(string role, uint zoneId = 0)
    {
        try
        {
            var options = TopologyRuntime.EventLoggingSettings;
            if (!TopologyRuntime.Enabled)
            {
                string path = Path.Combine(AppContext.BaseDirectory, "Config", "ServerDefaults.json");
                for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
                {
                    if (!Directory.Exists(Path.Combine(dir.FullName, "GatewayServer")) ||
                        !Directory.Exists(Path.Combine(dir.FullName, "ZoneServer"))) continue;
                    path = Path.Combine(dir.FullName, "Config", "ServerDefaults.json");
                    break;
                }
                if (File.Exists(path)) options = Read(JsonNode.Parse(File.ReadAllText(path))!.AsObject(), role);
            }
            if (options == null || !options.Enabled) return;
            bool global = role == "AccountServer";
            var scope = TopologyRuntime.Scope;
            int instance = 1;
            string? identity = TopologyRuntime.Instance;
            if (!global && identity != null && int.TryParse(identity[(identity.LastIndexOf(':') + 1)..], out int parsed)) instance = parsed;
            else if (role == "ZoneServer") instance = checked((int)zoneId);
            var source = new EventSource(role, global ? 0 : scope?.GroupId ?? options.LegacyGroupId,
                global ? 0 : scope?.ChannelId ?? options.LegacyChannelId, checked((int)zoneId), instance, Guid.NewGuid());
            var writer = new EventFileWriter(options, source);
            if (Interlocked.CompareExchange(ref _writer, writer, null) != null)
            { writer.DisposeAsync().AsTask().GetAwaiter().GetResult(); return; }
            // Do not attribute observational economy events to an inferred legacy group.
            Volatile.Write(ref _gameplayEnabled, options.GameplayObservationsEnabled && role == "ZoneServer" && scope != null ? 1 : 0);
            Volatile.Write(ref _saveReasonEnabled, options.SaveReasonEvidenceEnabled ? 1 : 0);
            _ = writer.Completion.ContinueWith(t => Report("writer fault: " + t.Exception!.GetBaseException().GetType().Name),
                CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        }
        catch (Exception ex) { Report("startup failed: " + ex.GetType().Name); }
    }

    public static void Stop()
    {
        Volatile.Write(ref _saveReasonEnabled, 0);
        Volatile.Write(ref _gameplayEnabled, 0);
        var writer = Interlocked.Exchange(ref _writer, null);
        if (writer == null) return;
        try
        {
            var task = writer.DisposeAsync().AsTask();
            if (!task.Wait(TimeSpan.FromSeconds(5)))
            {
                Report("shutdown drain timeout; .writing files retained");
                _ = task.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            }
        }
        catch (Exception ex) { Report("shutdown failed: " + ex.GetType().Name); }
        if (FailedEvents != 0) Report("observed event failures=" + FailedEvents);
    }

    private static void Report(string message)
    {
        try { LogThrottle.Warning("eventlog." + message.Split(':')[0], 1000, "[EventLog] {0}", message); }
        catch { }
        try
        {
            long now = Environment.TickCount64, next = Interlocked.Read(ref _nextConsoleReport);
            if (now >= next && Interlocked.CompareExchange(ref _nextConsoleReport, now + 1000, next) == next)
                Console.Error.WriteLine("[EventLog] " + message);
        }
        catch { }
    }

    private static void Failed(string reason)
    {
        long count = Interlocked.Increment(ref _failed);
        // Report first and periodic failures without flooding a saturated server.
        if (count == 1 || count % 100 == 0) Report(reason + ": count=" + count);
    }

    private static long? Id(ulong value) => value == 0 ? null : checked((long)value);

    private static Task Record(EventKind kind, EventResult result, ulong account, ulong character, ulong session, AuthMethod? method)
    {
        var writer = Volatile.Read(ref _writer);
        if (writer == null) return Task.CompletedTask;
        try
        {
            var value = new ServiceEvent(Guid.NewGuid(), DateTimeOffset.UtcNow, kind, result, Id(account), Id(character),
                TransportSessionId: session == 0 ? null : session, AuthMethod: method);
            if (!writer.TryWrite(value, out var receipt)) { Failed("event queue full or closed"); return Task.CompletedTask; }
            _ = receipt.ContinueWith(t =>
            {
                _ = t.Exception;
                Failed("event durable write failed");
            }, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            return receipt;
        }
        catch (Exception ex) { Failed("event rejected: " + ex.GetType().Name); return Task.CompletedTask; }
    }

    public static void GameplayCaptureFailed() => Failed("gameplay capture failed");

    public static void Gameplay(ulong character, ulong session, GameplayObservation observation, Guid? correlationId = null)
    {
        if (!GameplayEnabled) return;
        var writer = Volatile.Read(ref _writer);
        if (writer == null) return;
        try
        {
            var value = new ServiceEvent(Guid.NewGuid(), DateTimeOffset.UtcNow, EventKind.GameplayObserved,
                EventResult.Normal, CharacterId: Id(character), CorrelationId: correlationId ?? Guid.NewGuid(),
                TransportSessionId: session, Gameplay: observation);
            if (!writer.TryWrite(value, out var receipt)) { Failed("gameplay queue full or closed"); return; }
            _ = receipt.ContinueWith(t =>
            {
                _ = t.Exception;
                Failed("gameplay durable write failed");
            }, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        }
        catch (Exception ex) { Failed("gameplay rejected: " + ex.GetType().Name); }
    }

    public static void SaveReasonCandidate(ulong character, SaveReasonEvidence evidence)
    {
        if (!SaveReasonEnabled) return;
        var writer = Volatile.Read(ref _writer);
        if (writer == null) return;
        try
        {
            var value = new ServiceEvent(Guid.NewGuid(), DateTimeOffset.UtcNow, EventKind.SaveReasonCandidate,
                EventResult.Normal, CharacterId: Id(character), SaveReason: evidence);
            if (!writer.TryWrite(value, out var receipt)) { Failed("save evidence queue full or closed"); return; }
            _ = receipt.ContinueWith(t => { _ = t.Exception; Failed("save evidence write failed"); },
                CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        }
        catch (Exception ex) { Failed("save evidence rejected: " + ex.GetType().Name); }
    }

    public static async Task Auth(string operation, AccountResult result, ulong account = 0, ulong session = 0)
    {
        if (operation is not ("register" or "login" or "token" or "ticket")) return;
        bool success = result == AccountResult.Ok;
        if (success && account == 0) { Failed("successful auth without account"); return; }
        var kind = operation == "register"
            ? (success ? EventKind.RegistrationSucceeded : EventKind.RegistrationFailed)
            : (success ? EventKind.LoginSucceeded : EventKind.LoginFailed);
        var mapped = result switch
        {
            AccountResult.Ok => EventResult.Success,
            AccountResult.BadCredentials => EventResult.InvalidCredentials,
            AccountResult.NameTaken => EventResult.DuplicateAccount,
            AccountResult.InvalidName or AccountResult.InvalidPassword => EventResult.InvalidInput,
            AccountResult.TooManyAttempts => EventResult.RateLimited,
            AccountResult.InvalidToken => EventResult.InvalidToken,
            AccountResult.TokenExpired => EventResult.TokenExpired,
            AccountResult.Busy => EventResult.Busy,
            AccountResult.Disabled => EventResult.Disabled,
            AccountResult.AlreadyAuthenticated => EventResult.AlreadyAuthenticated,
            AccountResult.ServerError => EventResult.Error,
            _ => EventResult.Rejected
        };
        var receipt = Record(kind, mapped, account, 0, session, operation switch
        { "token" => AuthMethod.Token, "ticket" => AuthMethod.Ticket, _ => AuthMethod.Password });
        try { await receipt.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
        catch (TimeoutException) { Report("auth event durability pending after deadline"); }
        catch (Exception) { /* The receipt continuation reports the failure; preserve auth outcome. */ }
    }

    public static void Session(EventKind kind, EventResult reason, ulong account, ulong character, ulong session)
        => _ = Record(kind, reason, account, character, session, null);
}
