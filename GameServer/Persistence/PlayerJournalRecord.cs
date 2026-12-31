using System;
using System.IO;
using System.Buffers.Binary;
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
    public const ushort FencedHashVersion = 2;
    private const int FencedHeaderSize = 44; // GSJF + server GUID + epoch LE + instance GUID
    private static ReadOnlySpan<byte> FencedMagic => "GSJF"u8;
    public ProducerIdentity? Producer { get; private init; }

    private static void WriteProducer(Span<byte> target, ProducerIdentity producer)
    {
        producer.Validate();
        FencedMagic.CopyTo(target);
        producer.ServerId.TryWriteBytes(target.Slice(4,16));
        BinaryPrimitives.WriteUInt64LittleEndian(target.Slice(20,8),producer.InstanceEpoch);
        producer.InstanceId.TryWriteBytes(target.Slice(28,16));
    }

    // V2 receipt commits the exact producer alongside the immutable V1 payload hash.
    public static byte[] ComputeFencedReceiptHash(PlayerState state, Guid transferId, bool release, ProducerIdentity producer)
    {
        ArgumentNullException.ThrowIfNull(producer);
        if (transferId == Guid.Empty) throw new ArgumentException("Fenced journal requires owned transfer.");
        Span<byte> input = stackalloc byte[FencedHeaderSize+32];
        WriteProducer(input,producer);
        ComputeReceiptHash(state,transferId,release).AsSpan().CopyTo(input.Slice(FencedHeaderSize));
        return SHA256.HashData(input);
    }

    public static byte[] EncodeFenced(PlayerState state, Guid transferId, bool release, ProducerIdentity producer)
    {
        if (transferId == Guid.Empty) throw new ArgumentException("Fenced journal requires owned transfer.");
        byte[] inner = Encode(state,transferId,release,true);
        byte[] data = new byte[FencedHeaderSize+inner.Length];
        WriteProducer(data,producer);
        inner.AsSpan().CopyTo(data.AsSpan(FencedHeaderSize));
        return data;
    }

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
        if (data.Length == ZoneStateSave.PacketSize + HeaderSize + FencedHeaderSize)
        {
            if (!data.Slice(0,4).SequenceEqual(FencedMagic)) throw new InvalidDataException("Unknown fenced journal envelope.");
            var producer = new ProducerIdentity(new Guid(data.Slice(4,16)),
                BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(20,8)),new Guid(data.Slice(28,16)));
            PlayerJournalRecord record = Decode(data.Slice(FencedHeaderSize));
            if (!record.RequiresReceipt || record.TransferId == Guid.Empty || record.Producer != null)
                throw new InvalidDataException("Invalid fenced journal transfer.");
            try { producer.Validate(); }
            catch (ArgumentException e) { throw new InvalidDataException("Invalid fenced journal producer.",e); }
            return record with { Producer = producer };
        }
        if (data.Length != ZoneStateSave.PacketSize && data.Length != ZoneStateSave.PacketSize + 17 &&
            data.Length != ZoneStateSave.PacketSize + HeaderSize)
            throw new InvalidDataException("Unknown journal record length.");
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
