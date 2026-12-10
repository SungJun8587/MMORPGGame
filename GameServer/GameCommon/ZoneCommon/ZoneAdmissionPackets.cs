using System;
using System.Buffers.Binary;
using Game.Generated;

namespace Game.ZoneCommon;

// Wire codec only. Legacy handlers must reject extended packets until authority is wired.
public static class ZoneAdmissionPackets
{
    public const int EnterSize = ZoneEnterReq.Size + 32;
    public const int EnterResponseSize = ZoneEnterRes.Size + 32;
    public static byte[] BuildEnterResponse(ZoneEnterRes response, Guid generation, Guid reservation)
    {
        Validate(response.ClientSessionId, response.CharId, generation, reservation);
        byte[] packet = new byte[EnterResponseSize];
        response.Write(packet.AsSpan(0, ZoneEnterRes.Size));
        WriteSuffix(packet, ZoneEnterRes.Size, (ushort)ZoneEnterRes.Type, generation, reservation);
        return packet;
    }
    public static bool TryReadEnterResponse(ReadOnlySpan<byte> packet, out ZoneEnterRes response,
        out Guid generation, out Guid reservation)
    {
        response = default; generation = reservation = Guid.Empty;
        return packet.Length == EnterResponseSize && PacketIO.HasValidHeader(packet, (ushort)ZoneEnterRes.Type)
            && ZoneEnterRes.TryRead(packet, out response) && response.Success <= 1
            && response.ClientSessionId != 0 && response.CharId != 0
            && ReadSuffix(packet, ZoneEnterRes.Size, out generation, out reservation);
    }

    public const int LeaveSize = ZoneLeaveReq.Size + 32;

    public static byte[] BuildEnter(ZoneEnterReq request, Guid generation, Guid reservation)
    {
        Validate(request.ClientSessionId, request.CharId, generation, reservation);
        byte[] packet = new byte[EnterSize];
        request.Write(packet.AsSpan(0, ZoneEnterReq.Size));
        WriteSuffix(packet, ZoneEnterReq.Size, (ushort)ZoneEnterReq.Type, generation, reservation);
        return packet;
    }

    public static byte[] BuildLeave(ZoneLeaveReq request, Guid generation, Guid reservation)
    {
        Validate(request.ClientSessionId, request.CharId, generation, reservation);
        byte[] packet = new byte[LeaveSize];
        request.Write(packet.AsSpan(0, ZoneLeaveReq.Size));
        WriteSuffix(packet, ZoneLeaveReq.Size, (ushort)ZoneLeaveReq.Type, generation, reservation);
        return packet;
    }

    public static bool TryReadEnter(ReadOnlySpan<byte> packet, out ZoneEnterReq request,
        out Guid generation, out Guid reservation)
    {
        request = default; generation = reservation = Guid.Empty;
        return packet.Length == EnterSize && PacketIO.HasValidHeader(packet, (ushort)ZoneEnterReq.Type)
            && ZoneEnterReq.TryRead(packet, out request)
            && ReadSuffix(packet, ZoneEnterReq.Size, out generation, out reservation)
            && request.ClientSessionId != 0 && request.CharId != 0;
    }

    public static bool TryReadLeave(ReadOnlySpan<byte> packet, out ZoneLeaveReq request,
        out Guid generation, out Guid reservation)
    {
        request = default; generation = reservation = Guid.Empty;
        return packet.Length == LeaveSize && PacketIO.HasValidHeader(packet, (ushort)ZoneLeaveReq.Type)
            && ZoneLeaveReq.TryRead(packet, out request)
            && ReadSuffix(packet, ZoneLeaveReq.Size, out generation, out reservation)
            && request.ClientSessionId != 0 && request.CharId != 0;
    }

    // Server-only positive removal acknowledgement. Never emit for an unverified removal.
    public const ushort LeaveAckType = 1098;
    public const int LeaveAckSize = PacketIO.HeaderSize + 48;

    public static byte[] BuildLeaveAck(ulong session, ulong character, Guid generation, Guid reservation)
    {
        Validate(session, character, generation, reservation);
        byte[] packet = new byte[LeaveAckSize];
        PacketIO.WriteHeader(packet, packet.Length, LeaveAckType);
        int offset = PacketIO.HeaderSize;
        BinaryPrimitives.WriteUInt64LittleEndian(packet.AsSpan(offset, 8), session);
        BinaryPrimitives.WriteUInt64LittleEndian(packet.AsSpan(offset + 8, 8), character);
        generation.TryWriteBytes(packet.AsSpan(offset + 16, 16));
        reservation.TryWriteBytes(packet.AsSpan(offset + 32, 16));
        return packet;
    }

    public static bool TryReadLeaveAck(ReadOnlySpan<byte> packet, out ulong session,
        out ulong character, out Guid generation, out Guid reservation)
    {
        session = character = 0;
        generation = reservation = Guid.Empty;
        if (packet.Length != LeaveAckSize || !PacketIO.HasValidHeader(packet, LeaveAckType)) return false;
        int offset = PacketIO.HeaderSize;
        session = BinaryPrimitives.ReadUInt64LittleEndian(packet.Slice(offset, 8));
        character = BinaryPrimitives.ReadUInt64LittleEndian(packet.Slice(offset + 8, 8));
        return session != 0 && character != 0 && ReadSuffix(packet, offset + 16, out generation, out reservation);
    }

    // Experimental combined wire format. Existing owned handlers reject these sizes.
    public static int OwnedEnterSize => ZoneOwnedEnter.PacketSize + 32;
    public static int OwnedEnterAckSize => ZoneOwnedEnterAck.PacketSize + 32;

    public static byte[] BuildOwnedEnter(ZoneOwnedEnter entry, Guid generation, Guid reservation)
    {
        Validate(entry.ClientSessionId, entry.CharId, generation, reservation);
        byte[] packet = new byte[OwnedEnterSize];
        entry.Write(packet.AsSpan(0, ZoneOwnedEnter.PacketSize));
        WriteSuffix(packet, ZoneOwnedEnter.PacketSize, PlayerStatePacketType.OwnedEnter, generation, reservation);
        return packet;
    }

    public static bool TryReadOwnedEnter(ReadOnlySpan<byte> packet, out ZoneOwnedEnter entry,
        out Guid generation, out Guid reservation)
    {
        entry = default; generation = reservation = Guid.Empty;
        if (packet.Length != OwnedEnterSize || !PacketIO.HasValidHeader(packet, PlayerStatePacketType.OwnedEnter)) return false;
        Span<byte> legacy = stackalloc byte[ZoneOwnedEnter.PacketSize];
        packet.Slice(0, legacy.Length).CopyTo(legacy);
        PacketIO.WriteHeader(legacy, legacy.Length, PlayerStatePacketType.OwnedEnter);
        return ZoneOwnedEnter.TryRead(legacy, out entry) && ReadSuffix(packet, legacy.Length, out generation, out reservation);
    }

    public static byte[] BuildOwnedEnterAck(ZoneOwnedEnterAck ack, Guid generation, Guid reservation)
    {
        Validate(ack.Entry.ClientSessionId, ack.Entry.CharId, generation, reservation);
        byte[] packet = new byte[OwnedEnterAckSize];
        ack.Write(packet.AsSpan(0, ZoneOwnedEnterAck.PacketSize));
        WriteSuffix(packet, ZoneOwnedEnterAck.PacketSize, PlayerStatePacketType.OwnedEnterAck, generation, reservation);
        return packet;
    }

    public static bool TryReadOwnedEnterAck(ReadOnlySpan<byte> packet, out ZoneOwnedEnterAck ack,
        out Guid generation, out Guid reservation)
    {
        ack = default; generation = reservation = Guid.Empty;
        if (packet.Length != OwnedEnterAckSize || !PacketIO.HasValidHeader(packet, PlayerStatePacketType.OwnedEnterAck)) return false;
        Span<byte> legacy = stackalloc byte[ZoneOwnedEnterAck.PacketSize];
        packet.Slice(0, legacy.Length).CopyTo(legacy);
        PacketIO.WriteHeader(legacy, legacy.Length, PlayerStatePacketType.OwnedEnterAck);
        return ZoneOwnedEnterAck.TryRead(legacy, out ack) && ReadSuffix(packet, legacy.Length, out generation, out reservation);
    }

    public static int OwnedRestoreSize => ZoneOwnedRestore.PacketSize + 32;

    public static byte[] BuildOwnedRestore(ZoneOwnedRestore value, Guid generation, Guid reservation)
    {
        if (generation == Guid.Empty || reservation == Guid.Empty)
            throw new ArgumentException("Admission identity required.");
        byte[] packet = new byte[OwnedRestoreSize];
        value.Write(packet.AsSpan(0, ZoneOwnedRestore.PacketSize));
        WriteSuffix(packet, ZoneOwnedRestore.PacketSize, PlayerStatePacketType.OwnedRestore, generation, reservation);
        return packet;
    }

    public static bool TryReadOwnedRestore(ReadOnlySpan<byte> packet, out ZoneOwnedRestore value,
        out Guid generation, out Guid reservation)
    {
        value = default; generation = reservation = Guid.Empty;
        if (packet.Length != OwnedRestoreSize || !PacketIO.HasValidHeader(packet, PlayerStatePacketType.OwnedRestore)) return false;
        if (!ReadSuffix(packet, ZoneOwnedRestore.PacketSize, out generation, out reservation)) return false;
        byte[] legacy = packet.Slice(0, ZoneOwnedRestore.PacketSize).ToArray();
        PacketIO.WriteHeader(legacy, legacy.Length, PlayerStatePacketType.OwnedRestore);
        return ZoneOwnedRestore.TryRead(legacy, out value);
    }

    public static int OwnedRestoreAckSize => ZoneOwnedRestoreAck.PacketSize + 32;

    public static byte[] BuildOwnedRestoreAck(ZoneOwnedRestoreAck value, Guid generation, Guid reservation)
    {
        if (generation == Guid.Empty || reservation == Guid.Empty)
            throw new ArgumentException("Admission identity required.");
        byte[] packet = new byte[OwnedRestoreAckSize];
        value.Write(packet.AsSpan(0, ZoneOwnedRestoreAck.PacketSize));
        WriteSuffix(packet, ZoneOwnedRestoreAck.PacketSize, PlayerStatePacketType.OwnedRestoreAck, generation, reservation);
        return packet;
    }

    public static bool TryReadOwnedRestoreAck(ReadOnlySpan<byte> packet, out ZoneOwnedRestoreAck value,
        out Guid generation, out Guid reservation)
    {
        value = default; generation = reservation = Guid.Empty;
        if (packet.Length != OwnedRestoreAckSize || !PacketIO.HasValidHeader(packet, PlayerStatePacketType.OwnedRestoreAck)) return false;
        if (!ReadSuffix(packet, ZoneOwnedRestoreAck.PacketSize, out generation, out reservation)) return false;
        byte[] legacy = packet.Slice(0, ZoneOwnedRestoreAck.PacketSize).ToArray();
        PacketIO.WriteHeader(legacy, legacy.Length, PlayerStatePacketType.OwnedRestoreAck);
        return ZoneOwnedRestoreAck.TryRead(legacy, out value);
    }

    public static int OwnedActivateSize => ZoneOwnedActivate.PacketSize + 32;

    public static byte[] BuildOwnedActivate(ZoneOwnedActivate value, Guid generation, Guid reservation)
    {
        if (generation == Guid.Empty || reservation == Guid.Empty)
            throw new ArgumentException("Admission identity required.");
        byte[] packet = new byte[OwnedActivateSize];
        value.Write(packet.AsSpan(0, ZoneOwnedActivate.PacketSize));
        WriteSuffix(packet, ZoneOwnedActivate.PacketSize, PlayerStatePacketType.OwnedActivate, generation, reservation);
        return packet;
    }

    public static bool TryReadOwnedActivate(ReadOnlySpan<byte> packet, out ZoneOwnedActivate value,
        out Guid generation, out Guid reservation)
    {
        value = default; generation = reservation = Guid.Empty;
        if (packet.Length != OwnedActivateSize || !PacketIO.HasValidHeader(packet, PlayerStatePacketType.OwnedActivate)) return false;
        if (!ReadSuffix(packet, ZoneOwnedActivate.PacketSize, out generation, out reservation)) return false;
        byte[] legacy = packet.Slice(0, ZoneOwnedActivate.PacketSize).ToArray();
        PacketIO.WriteHeader(legacy, legacy.Length, PlayerStatePacketType.OwnedActivate);
        return ZoneOwnedActivate.TryRead(legacy, out value);
    }

    public static int OwnedActivateAckSize => ZoneOwnedActivateAck.PacketSize + 32;

    public static byte[] BuildOwnedActivateAck(ZoneOwnedActivateAck value, Guid generation, Guid reservation)
    {
        if (generation == Guid.Empty || reservation == Guid.Empty)
            throw new ArgumentException("Admission identity required.");
        byte[] packet = new byte[OwnedActivateAckSize];
        value.Write(packet.AsSpan(0, ZoneOwnedActivateAck.PacketSize));
        WriteSuffix(packet, ZoneOwnedActivateAck.PacketSize, PlayerStatePacketType.OwnedActivateAck, generation, reservation);
        return packet;
    }

    public static bool TryReadOwnedActivateAck(ReadOnlySpan<byte> packet, out ZoneOwnedActivateAck value,
        out Guid generation, out Guid reservation)
    {
        value = default; generation = reservation = Guid.Empty;
        if (packet.Length != OwnedActivateAckSize || !PacketIO.HasValidHeader(packet, PlayerStatePacketType.OwnedActivateAck)) return false;
        if (!ReadSuffix(packet, ZoneOwnedActivateAck.PacketSize, out generation, out reservation)) return false;
        byte[] legacy = packet.Slice(0, ZoneOwnedActivateAck.PacketSize).ToArray();
        PacketIO.WriteHeader(legacy, legacy.Length, PlayerStatePacketType.OwnedActivateAck);
        return ZoneOwnedActivateAck.TryRead(legacy, out value);
    }

    public static int OwnedCancelSize => ZoneOwnedCancel.PacketSize + 32;

    public static byte[] BuildOwnedCancel(ZoneOwnedCancel value, Guid generation, Guid reservation)
    {
        if (generation == Guid.Empty || reservation == Guid.Empty)
            throw new ArgumentException("Admission identity required.");
        byte[] packet = new byte[OwnedCancelSize];
        value.Write(packet.AsSpan(0, ZoneOwnedCancel.PacketSize));
        WriteSuffix(packet, ZoneOwnedCancel.PacketSize, PlayerStatePacketType.OwnedCancel, generation, reservation);
        return packet;
    }

    public static bool TryReadOwnedCancel(ReadOnlySpan<byte> packet, out ZoneOwnedCancel value,
        out Guid generation, out Guid reservation)
    {
        value = default; generation = reservation = Guid.Empty;
        if (packet.Length != OwnedCancelSize || !PacketIO.HasValidHeader(packet, PlayerStatePacketType.OwnedCancel)) return false;
        if (!ReadSuffix(packet, ZoneOwnedCancel.PacketSize, out generation, out reservation)) return false;
        byte[] legacy = packet.Slice(0, ZoneOwnedCancel.PacketSize).ToArray();
        PacketIO.WriteHeader(legacy, legacy.Length, PlayerStatePacketType.OwnedCancel);
        return ZoneOwnedCancel.TryRead(legacy, out value);
    }

    public static int OwnedCancelAckSize => ZoneOwnedCancelAck.PacketSize + 32;

    public static byte[] BuildOwnedCancelAck(ZoneOwnedCancelAck value, Guid generation, Guid reservation)
    {
        if (generation == Guid.Empty || reservation == Guid.Empty)
            throw new ArgumentException("Admission identity required.");
        byte[] packet = new byte[OwnedCancelAckSize];
        value.Write(packet.AsSpan(0, ZoneOwnedCancelAck.PacketSize));
        WriteSuffix(packet, ZoneOwnedCancelAck.PacketSize, PlayerStatePacketType.OwnedCancelAck, generation, reservation);
        return packet;
    }

    public static bool TryReadOwnedCancelAck(ReadOnlySpan<byte> packet, out ZoneOwnedCancelAck value,
        out Guid generation, out Guid reservation)
    {
        value = default; generation = reservation = Guid.Empty;
        if (packet.Length != OwnedCancelAckSize || !PacketIO.HasValidHeader(packet, PlayerStatePacketType.OwnedCancelAck)) return false;
        if (!ReadSuffix(packet, ZoneOwnedCancelAck.PacketSize, out generation, out reservation)) return false;
        byte[] legacy = packet.Slice(0, ZoneOwnedCancelAck.PacketSize).ToArray();
        PacketIO.WriteHeader(legacy, legacy.Length, PlayerStatePacketType.OwnedCancelAck);
        return ZoneOwnedCancelAck.TryRead(legacy, out value);
    }

    // Distinct wire length: a local cancellation ACK cannot satisfy durable removal.
    public static byte[] BuildDurableRemovalAck(ZoneOwnedCancelAck value, Guid generation, Guid reservation)
    {
        var packet = BuildOwnedCancelAck(value, generation, reservation);
        Array.Resize(ref packet, packet.Length + 1);
        packet[^1] = 1;
        PacketIO.WriteHeader(packet, packet.Length, PlayerStatePacketType.OwnedCancelAck);
        return packet;
    }

    public static bool TryReadDurableRemovalAck(ReadOnlySpan<byte> packet, out ZoneOwnedCancelAck value,
        out Guid generation, out Guid reservation)
    {
        value = default; generation = reservation = Guid.Empty;
        if (packet.Length != OwnedCancelAckSize + 1 || packet[^1] != 1 ||
            !PacketIO.HasValidHeader(packet, PlayerStatePacketType.OwnedCancelAck)) return false;
        var local = packet[..^1].ToArray();
        PacketIO.WriteHeader(local, local.Length, PlayerStatePacketType.OwnedCancelAck);
        return TryReadOwnedCancelAck(local, out value, out generation, out reservation);
    }

    public static int OwnedSaveSize => ZoneOwnedSave.PacketSize + 32;

    public static byte[] BuildOwnedSave(ZoneOwnedSave value, Guid generation, Guid reservation)
    {
        if (!value.Release || generation == Guid.Empty || reservation == Guid.Empty)
            throw new ArgumentException("Final admission identity required.");
        byte[] packet = new byte[OwnedSaveSize];
        value.Write(packet.AsSpan(0, ZoneOwnedSave.PacketSize));
        WriteSuffix(packet, ZoneOwnedSave.PacketSize, PlayerStatePacketType.OwnedSave, generation, reservation);
        return packet;
    }

    public static bool TryReadOwnedSave(ReadOnlySpan<byte> packet, out ZoneOwnedSave value,
        out Guid generation, out Guid reservation)
    {
        value = default; generation = reservation = Guid.Empty;
        if (packet.Length != OwnedSaveSize || !PacketIO.HasValidHeader(packet, PlayerStatePacketType.OwnedSave)) return false;
        if (!ReadSuffix(packet, ZoneOwnedSave.PacketSize, out generation, out reservation)) return false;
        byte[] legacy = packet.Slice(0, ZoneOwnedSave.PacketSize).ToArray();
        PacketIO.WriteHeader(legacy, legacy.Length, PlayerStatePacketType.OwnedSave);
        return ZoneOwnedSave.TryRead(legacy, out value) && value.Release;
    }

    public static int OwnedSaveAckSize => ZoneOwnedSaveAck.PacketSize + 32;

    public static byte[] BuildOwnedSaveAck(ZoneOwnedSaveAck value, Guid generation, Guid reservation)
    {
        if (!value.Release || generation == Guid.Empty || reservation == Guid.Empty)
            throw new ArgumentException("Final admission identity required.");
        byte[] packet = new byte[OwnedSaveAckSize];
        value.Write(packet.AsSpan(0, ZoneOwnedSaveAck.PacketSize));
        WriteSuffix(packet, ZoneOwnedSaveAck.PacketSize, PlayerStatePacketType.OwnedSaveAck, generation, reservation);
        return packet;
    }

    public static bool TryReadOwnedSaveAck(ReadOnlySpan<byte> packet, out ZoneOwnedSaveAck value,
        out Guid generation, out Guid reservation)
    {
        value = default; generation = reservation = Guid.Empty;
        if (packet.Length != OwnedSaveAckSize || !PacketIO.HasValidHeader(packet, PlayerStatePacketType.OwnedSaveAck)) return false;
        if (!ReadSuffix(packet, ZoneOwnedSaveAck.PacketSize, out generation, out reservation)) return false;
        byte[] legacy = packet.Slice(0, ZoneOwnedSaveAck.PacketSize).ToArray();
        PacketIO.WriteHeader(legacy, legacy.Length, PlayerStatePacketType.OwnedSaveAck);
        return ZoneOwnedSaveAck.TryRead(legacy, out value) && value.Release;
    }

    public static byte[] BuildFinalCleanupAck(ZoneOwnedSaveAck value, Guid generation, Guid reservation)
    {
        var packet = BuildOwnedSaveAck(value, generation, reservation);
        PacketIO.WriteHeader(packet, packet.Length, PlayerStatePacketType.OwnedFinalCleanupAck);
        return packet;
    }

    public static bool TryReadFinalCleanupAck(ReadOnlySpan<byte> packet, out ZoneOwnedSaveAck value,
        out Guid generation, out Guid reservation)
    {
        value = default; generation = reservation = Guid.Empty;
        if (packet.Length != OwnedSaveAckSize || !PacketIO.HasValidHeader(packet, PlayerStatePacketType.OwnedFinalCleanupAck)) return false;
        var copy = packet.ToArray();
        PacketIO.WriteHeader(copy, copy.Length, PlayerStatePacketType.OwnedSaveAck);
        return TryReadOwnedSaveAck(copy, out value, out generation, out reservation);
    }

    private static void Validate(ulong session, ulong character, Guid generation, Guid reservation)
    {
        if (session == 0 || character == 0 || generation == Guid.Empty || reservation == Guid.Empty)
            throw new ArgumentException("Admission identity required.");
    }
    private static void WriteSuffix(byte[] packet, int offset, ushort type, Guid generation, Guid reservation)
    {
        PacketIO.WriteHeader(packet, packet.Length, type);
        generation.TryWriteBytes(packet.AsSpan(offset, 16));
        reservation.TryWriteBytes(packet.AsSpan(offset + 16, 16));
    }
    private static bool ReadSuffix(ReadOnlySpan<byte> packet, int offset, out Guid generation, out Guid reservation)
    {
        generation = new Guid(packet.Slice(offset, 16));
        reservation = new Guid(packet.Slice(offset + 16, 16));
        return generation != Guid.Empty && reservation != Guid.Empty;
    }
}
