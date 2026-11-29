using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using Ignite.Protocol.Rudp;

namespace Ignite.Protocol.Tests.Rudp;

/// <summary>Console side of SCE RUDP for tests, on a loopback socket.</summary>
internal sealed class FakeRudpConsole : IDisposable
{
    public static readonly byte[] Cookie = "console-cookie"u8.ToArray();

    private readonly UdpClient _udp = new(new IPEndPoint(IPAddress.Loopback, 0));
    private IPEndPoint? _client;
    private ushort _counter = 0x7000;

    public IPEndPoint EndPoint => (IPEndPoint)_udp.Client.LocalEndPoint!;

    /// <summary>The counter of the next frame; a real console picks a new one for every handshake.</summary>
    public ushort NextCounter
    {
        set => _counter = value;
    }

    /// <summary>Creates the client side: a socket connected to this console.</summary>
    public Socket ConnectClient()
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Connect(EndPoint);
        return socket;
    }

    public async Task<List<RudpFrame>> ReceiveFramesAsync(CancellationToken cancellationToken)
    {
        var result = await _udp.ReceiveAsync(cancellationToken);
        _client = result.RemoteEndPoint;
        return RudpFrame.Parse(result.Buffer);
    }

    public async Task<RudpFrame> ReceiveAsync(ushort type, CancellationToken cancellationToken)
    {
        while (true)
        {
            foreach (var frame in await ReceiveFramesAsync(cancellationToken))
            {
                if (frame.Type == type)
                    return frame;
            }
        }
    }

    /// <summary>Answers INIT and COOKIE like a console and returns the client's COOKIE request.</summary>
    public async Task<RudpFrame> AcceptHandshakeAsync(CancellationToken cancellationToken)
    {
        await ReceiveAsync(RudpFrameType.InitRequest, cancellationToken);
        await SendAsync(RudpFrameType.InitResponse, [.. Counted(new byte[6]), .. Cookie], cancellationToken);
        var cookie = await ReceiveAsync(RudpFrameType.CookieRequest, cancellationToken);
        await SendAsync(RudpFrameType.CookieResponse, Counted([]), cancellationToken);
        return cookie;
    }

    /// <summary>Answers a whole HTTP-like exchange and returns the request the client sent.</summary>
    public async Task<byte[]> AnswerExchangeAsync(byte[] response, bool finish, CancellationToken cancellationToken)
    {
        await AcceptHandshakeAsync(cancellationToken);
        var request = await ReceiveAsync(RudpFrameType.Data, cancellationToken);
        await SendDataAsync(response, cancellationToken);
        if (finish)
        {
            await ReceiveAsync(RudpFrameType.Ack, cancellationToken);
            await SendAsync(RudpFrameType.Finish, [], cancellationToken);
        }

        return request.Data[2..].ToArray();
    }

    public Task SendDataAsync(byte[] payload, CancellationToken cancellationToken) =>
        SendAsync(RudpFrameType.Data, Counted(payload), cancellationToken);

    public Task SendDataAsync(ushort counter, byte[] payload, CancellationToken cancellationToken) =>
        SendAsync(RudpFrameType.Data, WithCounter(counter, payload), cancellationToken);

    public Task AcknowledgeAsync(ushort counter, CancellationToken cancellationToken)
    {
        var data = new byte[6];
        BinaryPrimitives.WriteUInt16BigEndian(data, _counter);
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(2), counter);
        return SendAsync(RudpFrameType.Ack, data, cancellationToken);
    }

    public Task SendAsync(ushort type, byte[] data, CancellationToken cancellationToken)
    {
        var datagram = new byte[RudpFrame.SizeOf(data.Length)];
        RudpFrame.Write(datagram, type, data);
        return SendRawAsync(datagram, cancellationToken);
    }

    public async Task SendRawAsync(byte[] datagram, CancellationToken cancellationToken) =>
        await _udp.SendAsync(datagram, _client!, cancellationToken);

    public void Dispose() => _udp.Dispose();

    private byte[] Counted(byte[] payload) => WithCounter(_counter++, payload);

    private static byte[] WithCounter(ushort counter, byte[] payload)
    {
        var data = new byte[2 + payload.Length];
        BinaryPrimitives.WriteUInt16BigEndian(data, counter);
        payload.CopyTo(data, 2);
        return data;
    }
}
