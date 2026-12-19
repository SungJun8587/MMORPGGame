using System;
using System.IO;
using System.Security.Cryptography;
using Game.ZoneCommon;

namespace Game.Persistence;

/// <summary>GS01DB envelope for receipt-capable backends. The outer Core.Util journal
/// framing is unchanged. Old packets are explicitly distinguishable by length.
/// No game-network protocol packet is changed.</summary>
public sealed record PlayerJournalRecord(PlayerState State, Guid TransferId, bool Release, bool RequiresReceipt)
{
    private const int HeaderSize = 21; // GSJB, mode, transfer GUID
    private static ReadOnlySpan<byte> Magic => "GSJB"u8;
    public const ushort HashVersion = 1;

    public static byte[] ComputeReceiptHash(PlayerState state, Guid transferId, bool release)
    {
        Validate(state, transferId, release);
        Span<byte> input = stackalloc byte[50]; // hash version, transfer ID, release, snapshot hash
        input[0] = (byte)HashVersion;
        transferId.TryWriteBytes(input.Slice(1, 16));
        input[17] = release ? (byte)1 : (byte)0;
        PlayerSavePayloadHash.Compute(state).AsSpan().CopyTo(input.Slice(18));
        return SHA256.HashData(input);
    }

    private static void Validate(PlayerState state, Guid transferId, bool release)
    {
        PlayerSavePayloadHash.Validate(state);
        if (transferId == Guid.Empty)
        {
            if (release) throw new ArgumentException("Ordinary journal save cannot release ownership.");
        }
        else if (!PlayerSavePayloadHash.IsVersioned(state) || state.Interim == release)
            throw new ArgumentException("Invalid owned journal state.");
    }

    public static byte[] Encode(PlayerState state, Guid transferId, bool release, bool requiresReceipt)
    {
        Validate(state, transferId, release);
        int offset = requiresReceipt ? HeaderSize : transferId == Guid.Empty ? 0 : 17;
        byte[] data = new byte[checked(offset + ZoneStateSave.PacketSize)];
        if (requiresReceipt)
        {
            Magic.CopyTo(data);
            data[4] = transferId == Guid.Empty ? (byte)0 : release ? (byte)2 : (byte)1;
            transferId.TryWriteBytes(data.AsSpan(5, 16));
        }
        else if (offset == 17)
        {
            data[0] = release ? (byte)1 : (byte)0;
            transferId.TryWriteBytes(data.AsSpan(1, 16));
        }
        if (new ZoneStateSave { State = state }.Write(data.AsSpan(offset)) != ZoneStateSave.PacketSize)
            throw new InvalidDataException("Invalid journal snapshot size.");
        PlayerJournalRecord decoded = Decode(data);
        // Verify all snapshots, including zero/zero legacy saves. Never record a truncated state.
        if (!PlayerSavePayloadHash.Matches(PlayerSavePayloadHash.Compute(state), PlayerSavePayloadHash.Compute(decoded.State)))
            throw new InvalidDataException("Snapshot cannot be represented losslessly in the journal.");
        return data;
    }

    public static PlayerJournalRecord Decode(ReadOnlySpan<byte> data)
    {
        bool receipt = data.Length == ZoneStateSave.PacketSize + HeaderSize;
        int offset = 0;
        Guid transfer = Guid.Empty;
        bool release = false;
        if (receipt)
        {
            if (!data.Slice(0, 4).SequenceEqual(Magic) || data[4] > 2)
                throw new InvalidDataException("Unknown player journal envelope.");
            offset = HeaderSize;
            transfer = new Guid(data.Slice(5, 16));
            if ((data[4] == 0) != (transfer == Guid.Empty))
                throw new InvalidDataException("Invalid player journal transfer.");
            release = data[4] == 2;
        }
        else if (data.Length == ZoneStateSave.PacketSize + 17)
        {
            offset = 17;
            transfer = new Guid(data.Slice(1, 16));
            if (data[0] > 1 || transfer == Guid.Empty)
                throw new InvalidDataException("Invalid legacy owned journal record.");
            release = data[0] == 1;
        }
        if (!ZoneStateSave.TryRead(data.Slice(offset), out ZoneStateSave save))
            throw new InvalidDataException("Invalid player journal packet.");
        try { Validate(save.State, transfer, release); }
        catch (ArgumentException e) { throw new InvalidDataException("Invalid player journal identity.", e); }
        return new PlayerJournalRecord(save.State, transfer, release, receipt);
    }
}
