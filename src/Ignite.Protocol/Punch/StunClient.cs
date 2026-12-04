using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace Ignite.Protocol.Punch;

/// <summary>
/// STUN binding requests (RFC 5389) sent from the socket being punched, to learn the public
/// address its NAT mapping uses (docs/protocol/16-hole-punching.md#stun).
/// </summary>
public static class StunClient
{
    public static readonly IReadOnlyList<DnsEndPoint> DefaultServers =
    [
        new("stun.l.google.com", 19302),
        new("stun1.l.google.com", 19302),
        new("stun.cloudflare.com", 3478),
        new("stun2.l.google.com", 19302),
    ];

    private const int HeaderSize = 20;
    private const ushort BindingRequest = 0x0001;
    private const ushort BindingResponse = 0x0101;
    private const ushort MappedAddress = 0x0001;
    private const ushort XorMappedAddress = 0x0020;
    private const uint MagicCookie = 0x2112A442;
    private const byte FamilyIpv4 = 0x01;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(2);

    /// <summary>Asks one server and returns the mapped address, or null when it does not answer.</summary>
    public static async Task<IPEndPoint?> QueryAsync(Socket socket, IPEndPoint server, CancellationToken cancellationToken = default) =>
        (await QueryAllAsync(socket, [server], cancellationToken))[0];

    /// <summary>
    /// Asks every server at once, in list order, and returns their mapped addresses in the same
    /// order (null for a server that did not answer). One wait covers all of them, so a server
    /// that is down costs no more than the others' answers.
    /// </summary>
    public static async Task<IPEndPoint?[]> QueryAllAsync(Socket socket, IReadOnlyList<IPEndPoint> servers, CancellationToken cancellationToken = default)
    {
        var transactions = servers.Select(_ => RandomNumberGenerator.GetBytes(12)).ToArray();
        var mapped = new IPEndPoint?[servers.Count];
        var buffer = new byte[512];
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Timeout);
        try
        {
            for (var i = 0; i < servers.Count; i++)
                await SendAsync(socket, BuildRequest(transactions[i]), servers[i], timeout.Token);

            var pending = servers.Count;
            while (pending > 0)
            {
                var result = await socket.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), timeout.Token);
                var response = buffer.AsSpan(0, result.ReceivedBytes);
                for (var i = 0; i < servers.Count; i++)
                {
                    if (mapped[i] is null && TryParseResponse(response, transactions[i], out var address))
                    {
                        mapped[i] = address;
                        pending--;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
        }
        catch (SocketException)
        {
        }

        return mapped;
    }

    // A server that cannot be reached (no route) is simply left unanswered.
    private static async Task SendAsync(Socket socket, byte[] request, IPEndPoint server, CancellationToken cancellationToken)
    {
        try
        {
            await socket.SendToAsync(request, SocketFlags.None, server, cancellationToken);
        }
        catch (SocketException)
        {
        }
    }

    internal static byte[] BuildRequest(ReadOnlySpan<byte> transactionId)
    {
        var request = new byte[HeaderSize];
        BinaryPrimitives.WriteUInt16BigEndian(request, BindingRequest);
        BinaryPrimitives.WriteUInt32BigEndian(request.AsSpan(4), MagicCookie);
        transactionId.CopyTo(request.AsSpan(8));
        return request;
    }

    internal static bool TryParseResponse(ReadOnlySpan<byte> response, ReadOnlySpan<byte> transactionId, out IPEndPoint mapped)
    {
        mapped = null!;
        if (response.Length < HeaderSize
            || BinaryPrimitives.ReadUInt16BigEndian(response) != BindingResponse
            || BinaryPrimitives.ReadUInt32BigEndian(response[4..]) != MagicCookie
            || !response.Slice(8, 12).SequenceEqual(transactionId))
        {
            return false;
        }

        var attributes = response[HeaderSize..Math.Min(response.Length, HeaderSize + BinaryPrimitives.ReadUInt16BigEndian(response[2..]))];
        IPEndPoint? plain = null;
        while (attributes.Length >= 4)
        {
            var type = BinaryPrimitives.ReadUInt16BigEndian(attributes);
            var length = BinaryPrimitives.ReadUInt16BigEndian(attributes[2..]);
            if (attributes.Length < 4 + length)
                break;
            var value = attributes.Slice(4, length);
            if (value.Length >= 8 && value[1] == FamilyIpv4)
            {
                var port = BinaryPrimitives.ReadUInt16BigEndian(value[2..]);
                var address = BinaryPrimitives.ReadUInt32BigEndian(value[4..]);
                if (type == XorMappedAddress)
                {
                    mapped = ToEndPoint(address ^ MagicCookie, (ushort)(port ^ (MagicCookie >> 16)));
                    return true;
                }

                if (type == MappedAddress)
                    plain = ToEndPoint(address, port);
            }

            attributes = attributes[Math.Min(attributes.Length, 4 + ((length + 3) & ~3))..];
        }

        mapped = plain!;
        return plain is not null;
    }

    private static IPEndPoint ToEndPoint(uint address, ushort port)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, address);
        return new IPEndPoint(new IPAddress(bytes), port);
    }
}
