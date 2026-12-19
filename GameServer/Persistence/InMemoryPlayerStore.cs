// InMemoryPlayerStore.cs : development/test only; not durable and not an ownership authority.
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Game.ZoneCommon;

namespace Game.Persistence;

public sealed class InMemoryPlayerStore : IPlayerStore, IPlayerSaveResultStore
{
    private readonly object _gate = new();
    private readonly Dictionary<ulong, PlayerState> _data = new();

    public int Count { get { lock (_gate) return _data.Count; } }

    public PlayerState? Peek(ulong charId)
    {
        lock (_gate) return _data.TryGetValue(charId, out PlayerState? state) ? PlayerStateCopy.Clone(state) : null;
    }

    public Task<PlayerState?> LoadAsync(ulong charId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(Peek(charId));
    }

    // Monotonic snapshots only: unlike MySQL this test store does not grant/fence owners.
    private PlayerSaveResult SaveLocked(PlayerState state)
    {
        if (_data.TryGetValue(state.CharId, out PlayerState? prior))
        {
            int cmp = PlayerState.CompareVersion(state, prior);
            if (cmp < 0) return PlayerSaveResult.StaleVersion;
            if (cmp == 0 && PlayerSavePayloadHash.IsVersioned(state))
                return PlayerSavePayloadHash.CompatibleEqualVersion(state, prior)
                    ? PlayerSaveResult.DuplicateVersion : PlayerSaveResult.ConflictingVersion;
        }
        _data[state.CharId] = PlayerStateCopy.Clone(state);
        return PlayerSaveResult.Applied;
    }

    public Task<PlayerSaveResult> SaveWithResultAsync(PlayerState state, CancellationToken ct)
    {
        PlayerSavePayloadHash.Validate(state);
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(SaveLocked(state));
        }
    }

    public Task<IReadOnlyDictionary<ulong, PlayerSaveResult>> SaveBatchWithResultsAsync(IReadOnlyList<PlayerState> states, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var selected = PlayerSavePayloadHash.SelectBatch(states);
        var results = new Dictionary<ulong, PlayerSaveResult>(selected.Count);
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            foreach (PlayerState state in selected.Values)
                results[state.CharId] = SaveLocked(state);
        }
        return Task.FromResult<IReadOnlyDictionary<ulong, PlayerSaveResult>>(results);
    }

    public async Task SaveAsync(PlayerState state, CancellationToken ct)
        => Check(state.CharId, await SaveWithResultAsync(state, ct).ConfigureAwait(false));

    public async Task SaveBatchAsync(IReadOnlyList<PlayerState> states, CancellationToken ct)
    {
        foreach (var result in await SaveBatchWithResultsAsync(states, ct).ConfigureAwait(false))
            Check(result.Key, result.Value);
    }

    private static void Check(ulong charId, PlayerSaveResult result)
    {
        if (result != PlayerSaveResult.Applied && result != PlayerSaveResult.DuplicateVersion && result != PlayerSaveResult.Unchanged)
            throw new InvalidOperationException($"Player save rejected: charId={charId}, result={result}.");
    }
}
