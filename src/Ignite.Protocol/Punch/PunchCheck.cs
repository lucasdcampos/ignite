using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace Ignite.Protocol.Punch;

/// <summary>Identifiers of both sides of a PSN session, as used by connectivity checks.</summary>
public sealed record PunchIds(byte[] ClientHashedId, ushort ClientSid, byte[] ConsoleHashedId, ushort ConsoleSid);

/// <summary>The 88-byte connectivity check datagrams (docs/protocol/16-hole-punching.md#connectivity-checks).</summary>
public static class PunchCheck
{
    public const int Size = 88;
    public const int RequestIdSize = 5;

    private const uint RequestType = 0x06000000;
    private const uint ResponseType = 0x07000000;
    private const int SenderHashedIdOffset = 0x04;
    private const int ReceiverHashedIdOffset = 0x24;
    private const int SenderSidOffset = 0x44;
    private const int ReceiverSidOffset = 0x46;
    private const int RequestIdOffset = 0x4B;
    private const int MappedAddressOffset = 0x50;
    private const int MappedPortOffset = 0x54;

    public static bool IsRequest(ReadOnlySpan<byte> datagram) => HasType(datagram, RequestType);

    public static bool IsResponse(ReadOnlySpan<byte> datagram) => HasType(datagram, ResponseType);

    public static ReadOnlySpan<byte> RequestId(ReadOnlySpan<byte> datagram) => datagram.Slice(RequestIdOffset, RequestIdSize);

    public static byte[] BuildRequest(PunchIds ids, ReadOnlySpan<byte> requestId)
    {
        var request = BuildHeader(RequestType, ids);
        requestId.CopyTo(request.AsSpan(RequestIdOffset));
        return request;
    }

    /// <summary>Answers a console request that came from <paramref name="source"/>.</summary>
    public static byte[] BuildResponse(PunchIds ids, ReadOnlySpan<byte> request, IPEndPoint source)
    {
        var response = BuildHeader(ResponseType, ids);
        RequestId(request).CopyTo(response.AsSpan(RequestIdOffset));

        var mapped = response.AsSpan(MappedAddressOffset);
        BinaryPrimitives.WriteUInt16BigEndian(mapped, ids.ClientSid);
        BinaryPrimitives.WriteUInt16BigEndian(mapped[2..], ids.ConsoleSid);
        BinaryPrimitives.WriteUInt16BigEndian(mapped[4..], ids.ClientSid);
        if (source.Address.AddressFamily == AddressFamily.InterNetwork)
        {
            var address = source.Address.GetAddressBytes();
            for (var i = 0; i < address.Length; i++)
                mapped[i] ^= address[i];
        }

        BinaryPrimitives.WriteUInt16BigEndian(
            response.AsSpan(MappedPortOffset),
            (ushort)(BinaryPrimitives.ReadUInt16BigEndian(response.AsSpan(MappedPortOffset)) ^ source.Port));
        return response;
    }

    private static byte[] BuildHeader(uint type, PunchIds ids)
    {
        var datagram = new byte[Size];
        BinaryPrimitives.WriteUInt32BigEndian(datagram, type);
        ids.ClientHashedId.CopyTo(datagram, SenderHashedIdOffset);
        ids.ConsoleHashedId.CopyTo(datagram, ReceiverHashedIdOffset);
        BinaryPrimitives.WriteUInt16BigEndian(datagram.AsSpan(SenderSidOffset), ids.ClientSid);
        BinaryPrimitives.WriteUInt16BigEndian(datagram.AsSpan(ReceiverSidOffset), ids.ConsoleSid);
        return datagram;
    }

    private static bool HasType(ReadOnlySpan<byte> datagram, uint type) =>
        datagram.Length == Size && BinaryPrimitives.ReadUInt32BigEndian(datagram) == type;
}
