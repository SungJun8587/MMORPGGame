using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text.Json;
using Game.ZoneCommon;

namespace Game.Persistence;

/// <summary>Version 1 hashes the full ordered snapshot, not its truncated wire encoding.
/// Changes to the serialized schema require a new hash version. Never synthesize a receipt
/// from a database read (ordering and transient fields may have changed).</summary>
public static class PlayerSavePayloadHash
{
    private static readonly JsonSerializerOptions Options = new() { IncludeFields = true };
    public const ushort HashVersion = 1;

    public static bool IsVersioned(PlayerState state) => state.OwnershipEpoch != 0;

    public static void Validate(PlayerState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (state.CharId == 0 || (state.OwnershipEpoch == 0) != (state.SaveRevision == 0))
            throw new ArgumentException("Invalid character or save version.", nameof(state));
    }

    public static byte[] Compute(PlayerState state)
    {
        Validate(state);
        return SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { Version = HashVersion, State = state }, Options));
    }

    public static bool Matches(byte[]? committedHash, byte[] incomingHash)
        => committedHash != null && CryptographicOperations.FixedTimeEquals(committedHash, incomingHash);

    // Zero/zero snapshots retain their existing last-arrival behavior.
    public static bool CompatibleEqualVersion(PlayerState incoming, PlayerState previous)
        => !IsVersioned(incoming) || Matches(Compute(previous), Compute(incoming));

    public static PlayerSaveResult CompareReceipt(byte[]? committedHash, byte[] incomingHash)
        => committedHash == null ? PlayerSaveResult.UnverifiedVersion
            : Matches(committedHash, incomingHash) ? PlayerSaveResult.DuplicateVersion : PlayerSaveResult.ConflictingVersion;

    /// <summary>Select the highest version per character. Equal version conflicts at
    /// the selected version reject the entire batch before any persistence takes place.
    /// Legacy zero/zero snapshots retain last-arrival semantics.</summary>
    public static Dictionary<ulong, PlayerState> SelectBatch(IReadOnlyList<PlayerState> states)
    {
        ArgumentNullException.ThrowIfNull(states);
        var selected = new Dictionary<ulong, PlayerState>(states.Count);
        var conflicts = new HashSet<ulong>();
        foreach (PlayerState state in states)
        {
            Validate(state);
            if (!selected.TryGetValue(state.CharId, out PlayerState? existing)
                || PlayerState.CompareVersion(state, existing) > 0)
            {
                selected[state.CharId] = state;
                conflicts.Remove(state.CharId);
            }
            else if (PlayerState.CompareVersion(state, existing) == 0)
            {
                if (!CompatibleEqualVersion(state, existing)) conflicts.Add(state.CharId);
                else if (!IsVersioned(state)) selected[state.CharId] = state;
            }
        }
        if (conflicts.Count != 0)
            throw new InvalidOperationException("Conflicting payloads for the same selected character save version.");
        return selected;
    }
}
