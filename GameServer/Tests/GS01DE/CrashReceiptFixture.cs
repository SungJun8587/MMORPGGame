using System.Text.Json;
using Game.Persistence;
using Game.ZoneCommon;

namespace Game.Server.GS01DE;

// This is a test-only, single-operation durable model, NOT a database.
// The parent kills the child only after a gate is reached (never inside a
// ledger replacement). It models lost DB responses, not power-loss durability.
internal sealed record FixtureLedger(Guid OperationId, string Hash, bool ReceiptPresent,
    int ApplyCount, ulong CharId, uint Amount, ulong Revision)
{
    public static readonly FixtureLedger Empty = new(Guid.Empty, "", false, 0, 0, 0, 0);
}

internal enum CrashPoint { BeforeCommit, AfterCommit, BeforeCleanup, AfterCleanup }
internal sealed record CrashScenario(string Name, CrashPoint Point, bool Versioned, bool QueueSecond = false)
{
    public bool Acked => Point is CrashPoint.BeforeCleanup or CrashPoint.AfterCleanup;
    public bool Committed => Point != CrashPoint.BeforeCommit;
    public bool Blocked => !Versioned && !Committed;
    public bool ReceiptBefore => Point is CrashPoint.AfterCommit or CrashPoint.BeforeCleanup;
}

internal sealed class CrashReceiptFixture : IPlayerStore, IJournaledPlayerSaveStore
{
    private readonly string _ledgerPath;
    private readonly CrashScenario? _scenario;
    private readonly string _token;
    internal readonly TaskCompletionSource<Guid> GateEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal readonly TaskCompletionSource<bool> GateReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal readonly List<(Guid Id, bool AllowApply)> Attempts = new();
    internal readonly List<Guid> Cleanups = new();

    public CrashReceiptFixture(string directory, CrashScenario? scenario = null, string token = "")
    {
        _ledgerPath = Path.Combine(directory, "fixture-ledger.json");
        _scenario = scenario;
        _token = token;
    }

    public FixtureLedger ReadLedger()
    {
        if (!File.Exists(_ledgerPath)) return FixtureLedger.Empty;
        return JsonSerializer.Deserialize<FixtureLedger>(File.ReadAllBytes(_ledgerPath))
            ?? throw new InvalidDataException("Empty fixture ledger.");
    }

    private void Commit(FixtureLedger ledger)
    {
        // Same-directory replace after Flush(true). Gates occur only once the
        // replacement returns; this does not model an interrupted DB transaction.
        string temp = _ledgerPath + ".tmp";
        using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, ledger);
            stream.Flush(true);
        }
        File.Move(temp, _ledgerPath, overwrite: true);
    }

    private async Task PauseAsync(CrashPoint point, Guid operationId, CancellationToken ct)
    {
        if (_scenario is not { } scenario || scenario.Point != point) return;
        GateEntered.TrySetResult(operationId);
        if (scenario.QueueSecond)
            await GateReady.Task.WaitAsync(TimeSpan.FromSeconds(25), ct).ConfigureAwait(false);
        // The parent validates the random token and operation ID, and only
        // terminates the Process object it started. No arbitrary PID accepted.
        Console.WriteLine($"GS01DE_GATE {_token} {operationId:N}");
        Console.Out.Flush();
        await Task.Delay(System.Threading.Timeout.Infinite, ct).ConfigureAwait(false);
    }

    public Task VerifyJournalStoreAsync(CancellationToken ct) => Task.CompletedTask;

    public Task<PlayerState?> LoadAsync(ulong charId, CancellationToken ct)
        => throw new NotSupportedException("Fixture is only for the journal crash path.");
    public Task SaveAsync(PlayerState state, CancellationToken ct) => throw new NotSupportedException();
    public Task SaveBatchAsync(IReadOnlyList<PlayerState> states, CancellationToken ct) => throw new NotSupportedException();

    public async Task<PlayerSaveResult> SaveJournaledAsync(Guid operationId, PlayerState state, Guid transferId,
        bool release, bool allowApply, CancellationToken ct)
    {
        Attempts.Add((operationId, allowApply));
        if (transferId != Guid.Empty || release || state.CharId != 1)
            throw new InvalidOperationException("Unexpected fixture operation.");
        await PauseAsync(CrashPoint.BeforeCommit, operationId, ct).ConfigureAwait(false);
        string hash = Convert.ToHexString(PlayerJournalRecord.ComputeReceiptHash(state, transferId, release));
        FixtureLedger ledger = ReadLedger();
        if (ledger.ReceiptPresent && ledger.OperationId == operationId)
            return ledger.Hash == hash ? PlayerSaveResult.DuplicateOperation : PlayerSaveResult.ConflictingVersion;
        if (!allowApply) return PlayerSaveResult.UnverifiedVersion;
        if (ledger.ApplyCount != 0) throw new InvalidOperationException("Fixture detected an unexpected second application.");
        Commit(new FixtureLedger(operationId, hash, true, 1, state.CharId, state.Items.Single().Value, state.SaveRevision));
        await PauseAsync(CrashPoint.AfterCommit, operationId, ct).ConfigureAwait(false);
        return PlayerSaveResult.Applied;
    }

    public async Task ForgetJournalReceiptAsync(Guid operationId, CancellationToken ct)
    {
        Cleanups.Add(operationId);
        await PauseAsync(CrashPoint.BeforeCleanup, operationId, ct).ConfigureAwait(false);
        FixtureLedger ledger = ReadLedger();
        if (ledger.OperationId != operationId || !ledger.ReceiptPresent)
            throw new InvalidOperationException("Fixture attempted unexpected cleanup.");
        Commit(ledger with { ReceiptPresent = false });
        await PauseAsync(CrashPoint.AfterCleanup, operationId, ct).ConfigureAwait(false);
    }
}
