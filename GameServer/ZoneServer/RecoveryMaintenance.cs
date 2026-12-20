using System;
using System.Linq;
using System.Threading;
using Game.Persistence;
using Game.ZoneCommon;

namespace Game.ZoneServer;

internal static class RecoveryVerification
{
    internal static string Compare(ZoneRecoveryRecord record, PlayerState? committed)
    {
        if (committed == null) return "MissingDbState";
        var held = record.Payload.State;
        if (committed.CharId != held.CharId) return "CharacterMismatch";
        if (held.OwnershipEpoch == 0 || committed.OwnershipEpoch == 0) return "LegacyUnverifiable";
        int order = PlayerState.CompareVersion(committed, held);
        if (order > 0) return "DbVersionNewer";
        if (order < 0) return "DbVersionOlder";
        return PlayerSavePayloadHash.CompatibleEqualVersion(committed, held)
            ? "EqualVersionEqualPayload" : "EqualVersionDifferentPayload";
    }

    // A version comparison alone cannot authorize retirement. Only exact final receipt
    // plus the same current released ownership and committed version count.
    internal static bool CanResolveOwnedFinal(ZoneRecoveryRecord record, PlayerState? committed,
        PlayerOwnershipSnapshot? before, PlayerOwnershipSnapshot? after, bool finalReceipt)
    {
        var state = record.Payload.State;
        return record.Kind == RecoveryRecordKind.OwnedFinal && record.Payload.Release &&
            record.Payload.TransferId != Guid.Empty && finalReceipt &&
            committed != null && committed.CharId == state.CharId &&
            PlayerState.CompareVersion(committed, state) == 0 &&
            before != null && before == after && before.CharId == state.CharId &&
            before.OwnershipEpoch == state.OwnershipEpoch && before.SaveRevision == state.SaveRevision &&
            before.TransferId == record.Payload.TransferId && before.Phase == PlayerOwnershipPhase.Released;
    }
}

internal static class RecoveryMaintenance
{
    internal static int Run(string[] args)
    {
        bool inspect = args[0] == "recovery-inspect";
        bool verify = args[0] == "recovery-verify";
        bool resolve = args[0] == "recovery-resolve-owned";
        if ((!inspect && !verify && !resolve) || args.Length != (inspect ? 3 : verify ? 4 : 5) ||
            !uint.TryParse(args[2], out uint zoneId) ||
            (resolve && args[4] != "--confirm-offline"))
        {
            Console.Error.WriteLine("Usage: recovery-inspect <root> <zone-id>");
            Console.Error.WriteLine("       recovery-verify <root> <zone-id> <record-id>");
            Console.Error.WriteLine("       recovery-resolve-owned <root> <zone-id> <record-id> --confirm-offline");
            return 1;
        }
        try
        {
            // Refuse a typo/new root rather than create an empty maintenance directory.
            if (!System.IO.Directory.Exists(ZoneRecoveryJournal.DirectoryFor(args[1], zoneId)))
                throw new System.IO.DirectoryNotFoundException();
            using var journal = new ZoneRecoveryJournal(args[1], zoneId);
            if (inspect)
            {
                foreach (var record in journal.Pending.OrderBy(r => r.Id))
                {
                    var s = record.Payload.State;
                    Console.WriteLine($"id={record.Id:N} kind={record.Kind} char={s.CharId} epoch={s.OwnershipEpoch} revision={s.SaveRevision} capturedUtc={new DateTime(record.CapturedUtcTicks, DateTimeKind.Utc):O}");
                }
                Console.WriteLine($"unresolved={journal.Pending.Count}");
                return 0;
            }
            if (!Guid.TryParseExact(args[3], "N", out Guid id))
                throw new ArgumentException("Invalid record id.");
            var target = journal.Pending.SingleOrDefault(r => r.Id == id);
            if (target == null)
            {
                Console.Error.WriteLine("Unresolved recovery record not found.");
                return 1;
            }
#if USE_MYSQL
            string? cs = Environment.GetEnvironmentVariable("GS04E_RECOVERY_MYSQL");
            if (string.IsNullOrWhiteSpace(cs))
            {
                Console.Error.WriteLine("Set GS04E_RECOVERY_MYSQL to the correct offline database (read-only account recommended).");
                return 1;
            }
            using var store = new Game.Persistence.MySql.MySqlPlayerStore(cs);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var state = target.Payload.State;
            // Read-only database operations. No saves, ownership transitions or receipt deletion.
            var before = store.LoadOwnershipAsync(state.CharId, timeout.Token).GetAwaiter().GetResult();
            var committed = store.LoadAsync(state.CharId, timeout.Token).GetAwaiter().GetResult();
            bool receipt = target.Kind == RecoveryRecordKind.OwnedFinal && target.Payload.Release &&
                store.HasCommittedFinalAsync(state, target.Payload.TransferId, timeout.Token).GetAwaiter().GetResult();
            var after = store.LoadOwnershipAsync(state.CharId, timeout.Token).GetAwaiter().GetResult();
            bool eligible = RecoveryVerification.CanResolveOwnedFinal(target, committed, before, after, receipt);
            Console.WriteLine($"comparison={RecoveryVerification.Compare(target, committed)} exactOwnedReceipt={receipt} offlineArchiveEligible={eligible}");
            if (!resolve) return 0;
            if (!eligible)
            {
                Console.Error.WriteLine("No exact released ownership proof. Hold retained.");
                return 2;
            }
            if (!journal.Resolve(target.Key)) throw new InvalidOperationException("Record not found.");
            Console.WriteLine("Exact owned final evidence archived locally; no database change.");
            return 0;
#else
            Console.Error.WriteLine("MySQL support is not compiled. Inspect remains available.");
            return 1;
#endif
        }
        catch (Exception ex)
        {
            // Never expose connection strings, state payloads or database exception detail.
            Console.Error.WriteLine("Recovery maintenance failed: " + ex.GetType().Name);
            return 1;
        }
    }
}
