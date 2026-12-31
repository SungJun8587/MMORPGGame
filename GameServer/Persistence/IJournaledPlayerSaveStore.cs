using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Game.ZoneCommon;

namespace Game.Persistence;

/// <summary>Durable journal operation identity is distinct from character version and ownership transfer.
/// A matching receipt is historical commit evidence, never a new authorization.
/// The effect and receipt must commit atomically. Operation IDs must never be reused.</summary>
public interface IJournaledPlayerSaveStore
{
    /// <summary>Fail startup before admission if the receipt schema is unavailable.</summary>
    Task VerifyJournalStoreAsync(CancellationToken ct);

    /// <summary>With allowApply=false only resolve a previously committed operation; no state mutation.
    /// A matching recorded operation returns DuplicateOperation, even if a newer state now exists.
    /// A different payload for the same operation ID is a conflict.</summary>
    Task<PlayerSaveResult> SaveJournaledAsync(Guid operationId, PlayerState state, Guid transferId,
        bool release, bool allowApply, CancellationToken ct);

    /// <summary>Called only after the local journal ACK has been durably written.
    /// Cleanup failure must not invalidate the already confirmed save. Do not reuse the ID.</summary>
    Task ForgetJournalReceiptAsync(Guid operationId, CancellationToken ct);
}

/// <summary>Explicit writer-bound storage. The producer identity must be provisioned
/// externally; no operation here grants a network or distributed writer fence.</summary>
public interface IProducerFencedJournalStore : IJournaledPlayerSaveStore, IProducerIdentityStore
{
    Task VerifyFencedJournalStoreAsync(CancellationToken ct);
    Task<ulong?> ReserveAsync(ulong charId, ulong epoch, ulong revision, Guid transferId, ProducerIdentity producer, CancellationToken ct);
    Task<bool> TransitionAsync(ulong charId, ulong epoch, ulong revision, Guid transferId, PlayerOwnershipPhase from, PlayerOwnershipPhase to, ProducerIdentity producer, CancellationToken ct);
    Task<PlayerSaveResult> SaveJournaledAsync(Guid operationId, PlayerState state, Guid transferId,
        bool release, bool allowApply, ProducerIdentity producer, CancellationToken ct);
    Task<bool> HasCommittedFinalAsync(PlayerState state, Guid transferId, ProducerIdentity producer, CancellationToken ct);
}

/// <summary>Optional startup-recovery optimization. Only IDs whose local ACK
/// has already been flushed may be passed here. A failure leaves harmless
/// retained receipts; it must not invalidate confirmed writes.</summary>
public interface IJournalReceiptBatchCleanupStore
{
    public const int MaxBatchSize = 128;
    Task ForgetJournalReceiptsAsync(IReadOnlyList<Guid> operationIds, CancellationToken ct);
}

/// <summary>A backend-classified recoverable failure. Local file errors and rejected versions
/// must not be converted to this exception. MayHaveCommitted prevents blind legacy replay.</summary>
public sealed class JournalSaveRetryException : Exception
{
    public bool MayHaveCommitted { get; }
    public JournalSaveRetryException(bool mayHaveCommitted, Exception innerException)
        : base(mayHaveCommitted ? "Journal DB commit outcome is uncertain." : "Journal DB retryable failure.", innerException)
        => MayHaveCommitted = mayHaveCommitted;
}
