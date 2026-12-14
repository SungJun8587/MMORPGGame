// PacketSession.cs : implementation of the PacketSession and PacketHeader classes.
using System;
using System.Buffers.Binary;

namespace Core.Net;

/// <summary>
/// 패킷 헤더 유틸. 헤더는 [size:ushort][id:ushort] (리틀 엔디안)이며 size 는 헤더를 포함한 전체 패킷 크기이다.
/// </summary>
public static class PacketHeader
{
    /// <summary>헤더 크기(바이트).</summary>
    public const int HeaderSize = 4;

    /// <summary>패킷 최대 크기(ushort 한계).</summary>
    public const int MaxPacketSize = ushort.MaxValue;

    public static ushort ReadSize(ReadOnlySpan<byte> packet) => BinaryPrimitives.ReadUInt16LittleEndian(packet);

    public static ushort ReadId(ReadOnlySpan<byte> packet) => BinaryPrimitives.ReadUInt16LittleEndian(packet.Slice(2));

    /// <summary>packet 의 앞 4바이트에 헤더를 기록한다.</summary>
    public static void Write(Span<byte> packet, ushort size, ushort id)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(packet, size);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.Slice(2), id);
    }
}

/// <summary>PacketFraming.Dispatch 가 패킷을 넘겨줄 세션.</summary>
internal interface IPacketSink
{
    bool IsConnected { get; }
    int MaxPacket { get; }
    void Deliver(ReadOnlySpan<byte> packet);
}

/// <summary>PacketSession 과 TlsPacketSession 이 함께 쓰는 패킷 경계 규약.</summary>
internal static class PacketFraming
{
    /// <summary>수신 버퍼가 이 세션이 받아들이는 최대 패킷을 담을 수 있는지 확인한다.</summary>
    public static void CheckCapacity(int recvBufferSize, int maxPacket)
    {
        int capacity = RecvBuffer.ComputeCapacity(recvBufferSize);
        if (capacity < maxPacket)
        {
            throw new ArgumentOutOfRangeException(
                nameof(recvBufferSize),
                $"수신 버퍼 용량({capacity})이 최대 패킷 크기 {maxPacket} 보다 작습니다.");
        }
    }

    /// <summary>buffer 맨 앞의 패킷 크기. 아직 다 도착하지 않았으면 0, 헤더가 잘못됐거나 maxPacket 을 넘으면 -1.</summary>
    public static int NextPacketSize(ReadOnlySpan<byte> buffer, int maxPacket)
    {
        if (buffer.Length < PacketHeader.HeaderSize)
            return 0;

        int packetSize = PacketHeader.ReadSize(buffer);
        if (packetSize < PacketHeader.HeaderSize || packetSize > maxPacket)
            return -1;

        return buffer.Length < packetSize ? 0 : packetSize;
    }

    /// <summary>buffer 에 완성돼 있는 패킷을 순서대로 sink 에 넘긴다. 처리한 바이트 수, 헤더가 잘못됐거나 최대 크기를 넘으면 -1.</summary>
    public static int Dispatch(IPacketSink sink, ReadOnlySpan<byte> buffer)
    {
        int processed = 0;

        // 핸들러가 Disconnect 했다면 같은 버퍼에 남은 패킷은 처리하지 않는다(끊긴 세션이 계속 명령을 실행하지 않게).
        while (sink.IsConnected)
        {
            int packetSize = NextPacketSize(buffer.Slice(processed), sink.MaxPacket);
            if (packetSize < 0)
                return -1; // 잘못된 헤더이거나 허용 크기 초과

            if (packetSize == 0)
                break; // 패킷이 아직 다 도착하지 않음

            sink.Deliver(buffer.Slice(processed, packetSize));
            processed += packetSize;
        }

        return processed;
    }
}

/// <summary>
/// TCP 스트림에서 헤더 기반으로 패킷 경계를 잘라 OnRecvPacket 으로 넘겨주는 세션.
/// </summary>
public abstract class PacketSession : Session, IPacketSink
{
    protected PacketSession(int recvBufferSize = NetConstants.BufferSizeDefault)
        : base(recvBufferSize)
    {
        // 수신 버퍼가 최대 패킷(ushort 한계)보다 작으면 큰 패킷이 올 때 이유 없이 끊기므로 생성 시점에 막는다.
        // 이 세션이 받아들이는 최대 패킷(MaxRecvPacketSize, 재정의는 상수여야 한다)만 들어가면 된다. 작은 버퍼를 쓰면 세션이 많을 때 메모리가 줄고 풀 반복 대여도 없어진다.
        PacketFraming.CheckCapacity(recvBufferSize, MaxRecvPacketSize);
    }

    /// <summary>
    /// 완성된 패킷이 있을 때마다 호출된다. 이 구간에서 예외가 나면 연결을 끊는다.
    /// </summary>
    /// <param name="packet">헤더를 포함한 전체 패킷. 반환 이후에는 무효이므로 보관하지 말 것.</param>
    protected abstract void OnRecvPacket(ReadOnlySpan<byte> packet);

    /// <summary>
    /// 이 세션이 받아들이는 패킷 최대 크기(헤더 포함). 헤더의 size 가 이 값을 넘으면 본문을 기다리지 않고 바로 연결을 끊는다.
    /// 기본값은 프로토콜 한계(ushort)이며, 신뢰할 수 없는 상대와 맺는 세션은 더 작게 재정의한다.
    /// </summary>
    protected virtual int MaxRecvPacketSize => PacketHeader.MaxPacketSize;

    protected sealed override int OnRecv(ReadOnlySpan<byte> buffer) => PacketFraming.Dispatch(this, buffer);

    int IPacketSink.MaxPacket => MaxRecvPacketSize;

    void IPacketSink.Deliver(ReadOnlySpan<byte> packet) => OnRecvPacket(packet);
}
