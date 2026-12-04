using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using Ignite.Protocol.Punch;
using static Ignite.Protocol.Tests.Support.TestBytes;

namespace Ignite.Protocol.Tests.Punch;

public class PunchTests
{
    private const long AccountId = 1234567890123;
    private static readonly byte[] ClientHashedId = Sequence(20, i => i + 1);
    private static readonly byte[] ConsoleHashedId = Sequence(20, i => 0xA0 + i);
    private static readonly PunchIds Ids = new(ClientHashedId, 0x1111, ConsoleHashedId, 0x2222);

    [Fact]
    public void StunRequest_IsBindingRequestWithCookie()
    {
        var request = StunClient.BuildRequest(Sequence(12, i => i));

        Assert.Equal(Hex("000100002112a442000102030405060708090a0b"), request);
    }

    [Fact]
    public void StunResponse_ReadsXorMappedAddress()
    {
        var transaction = Hex("b7e7a701bc34d686fa87dfae");
        var response = Hex("0101000c2112a442b7e7a701bc34d686fa87dfae" + "002000080001a147e112a643");

        Assert.True(StunClient.TryParseResponse(response, transaction, out var mapped));
        Assert.Equal(new IPEndPoint(IPAddress.Parse("192.0.2.1"), 32853), mapped);
        Assert.False(StunClient.TryParseResponse(response, Sequence(12, i => i), out _));
    }

    [Fact]
    public async Task StunQuery_AsksServerFromTheGivenSocket()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var server = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var socket = PathPuncher.CreateSocket();
        var serverTask = Task.Run(async () =>
        {
            var request = await server.ReceiveAsync(timeout.Token);
            var response = new byte[32];
            BinaryPrimitives.WriteUInt16BigEndian(response, 0x0101);
            BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(2), 12);
            request.Buffer.AsSpan(4, 16).CopyTo(response.AsSpan(4));
            Hex("002000080001a147e112a643").CopyTo(response, 20);
            await server.SendAsync(response, request.RemoteEndPoint, timeout.Token);
        });

        var mapped = await StunClient.QueryAsync(socket, (IPEndPoint)server.Client.LocalEndPoint!, timeout.Token);

        await serverTask;
        Assert.Equal(new IPEndPoint(IPAddress.Parse("192.0.2.1"), 32853), mapped);
    }

    [Fact]
    public async Task StunQueryAll_AsksEveryServerAtOnceAndKeepsTheirOrder()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var first = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var silent = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var third = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var socket = PathPuncher.CreateSocket();
        var firstMapping = new IPEndPoint(IPAddress.Parse("198.51.100.7"), 40000);
        var thirdMapping = new IPEndPoint(IPAddress.Parse("198.51.100.7"), 40002);

        // The third server answers first, so answers arrive out of order.
        var servers = Task.Run(async () =>
        {
            var toFirst = await first.ReceiveAsync(timeout.Token);
            var toThird = await third.ReceiveAsync(timeout.Token);
            await third.SendAsync(StunAnswer(toThird.Buffer, thirdMapping), toThird.RemoteEndPoint, timeout.Token);
            await first.SendAsync(StunAnswer(toFirst.Buffer, firstMapping), toFirst.RemoteEndPoint, timeout.Token);
        });

        var clock = System.Diagnostics.Stopwatch.StartNew();
        var mapped = await StunClient.QueryAllAsync(
            socket,
            [(IPEndPoint)first.Client.LocalEndPoint!, (IPEndPoint)silent.Client.LocalEndPoint!, (IPEndPoint)third.Client.LocalEndPoint!],
            timeout.Token);

        await servers;
        Assert.Equal([firstMapping, null, thirdMapping], mapped);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(3), "One wait covers every server.");
    }

    private static byte[] StunAnswer(byte[] request, IPEndPoint mapped)
    {
        var response = new byte[32];
        BinaryPrimitives.WriteUInt16BigEndian(response, 0x0101);
        BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(2), 12);
        request.AsSpan(4, 16).CopyTo(response.AsSpan(4));
        BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(20), 0x0020);
        BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(22), 8);
        response[25] = 0x01;
        BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(26), (ushort)(mapped.Port ^ 0x2112));
        BinaryPrimitives.WriteUInt32BigEndian(response.AsSpan(28), BinaryPrimitives.ReadUInt32BigEndian(mapped.Address.GetAddressBytes()) ^ 0x2112A442);
        return response;
    }

    [Fact]
    public void Serialize_WritesOfferInConsoleFieldOrder()
    {
        var message = new PunchMessage(PunchAction.Offer, 2, 0, new ConnectionRequest(0x1111, 0x2222, 2,
            [
                new PunchCandidate(CandidateType.Static, new IPEndPoint(IPAddress.Parse("203.0.113.7"), 50000)),
                new PunchCandidate(CandidateType.Local, new IPEndPoint(IPAddress.Parse("192.168.1.20"), 50000)),
            ],
            Sequence(20, i => 0xFB)));

        Assert.Equal(
            "{\"action\":\"OFFER\",\"reqId\":2,\"error\":0,\"connRequest\":{\"sid\":4369,\"peerSid\":8738,\"skey\":\"AAAAAAAAAAAAAAAAAAAAAA==\",\"natType\":2,"
            + "\"candidate\":[{\"type\":\"STATIC\",\"addr\":\"203.0.113.7\",\"mappedAddr\":\"0.0.0.0\",\"port\":50000,\"mappedPort\":0},"
            + "{\"type\":\"LOCAL\",\"addr\":\"192.168.1.20\",\"mappedAddr\":\"0.0.0.0\",\"port\":50000,\"mappedPort\":0}],"
            + "\"defaultRouteMacAddr\":\"\",\"localPeerAddr\":{\"accountId\":\"1234567890123\",\"platform\":\"REMOTE_PLAY\"},"
            + "\"localHashedId\":\"+/v7+/v7+/v7+/v7+/v7+/v7+/s=\"}}",
            message.Serialize(AccountId));
    }

    [Fact]
    public void Serialize_WritesAcknowledgementWithEmptyRequest()
    {
        Assert.Equal("{\"action\":\"RESULT\",\"reqId\":7,\"error\":0,\"connRequest\":{}}", PunchMessage.Acknowledge(7).Serialize(AccountId));
    }

    [Fact]
    public void Parse_AcceptsConsoleOfferWithoutPeerAddress()
    {
        var body = "{\"action\":\"OFFER\",\"reqId\":5,\"error\":0,\"connRequest\":{\"sid\":777,\"peerSid\":0,\"skey\":\"AAAAAAAAAAAAAAAAAAAAAA==\",\"natType\":2,"
            + "\"candidate\":[{\"type\":\"LOCAL\",\"addr\":\"192.168.0.130\",\"mappedAddr\":\"0.0.0.0\",\"port\":9295,\"mappedPort\":0},"
            + "{\"type\":\"STATIC\",\"addr\":\"198.51.100.4\",\"mappedAddr\":\"0.0.0.0\",\"port\":61234,\"mappedPort\":0}],"
            + "\"defaultRouteMacAddr\":\"aa:bb:cc:dd:ee:ff\",\"localPeerAddr\":,\"localHashedId\":\"" + Convert.ToBase64String(ConsoleHashedId) + "\"}}";

        var message = PunchMessage.Parse(body);

        Assert.NotNull(message);
        Assert.Equal(PunchAction.Offer, message.Action);
        Assert.Equal(5, message.RequestId);
        Assert.Equal(777, message.Request!.Sid);
        Assert.Equal(ConsoleHashedId, message.Request.LocalHashedId);
        Assert.Equal(
            [new IPEndPoint(IPAddress.Parse("192.168.0.130"), 9295), new IPEndPoint(IPAddress.Parse("198.51.100.4"), 61234)],
            message.Request.Candidates.Select(c => c.EndPoint));
        Assert.Equal(CandidateType.Local, message.Request.Candidates[0].Type);
    }

    [Fact]
    public void Parse_RejectsOtherBodies()
    {
        Assert.Null(PunchMessage.Parse("not json"));
        Assert.Equal(PunchAction.Result, PunchMessage.Parse("{\"action\":\"RESULT\",\"reqId\":3,\"error\":0,\"connRequest\":{}}")!.Action);
    }

    [Fact]
    public void CheckRequest_HasIdsAndRequestId()
    {
        var request = PunchCheck.BuildRequest(Ids, Hex("0102030405"));

        Assert.Equal(PunchCheck.Size, request.Length);
        Assert.Equal(Hex("06000000"), request[..4]);
        Assert.Equal(ClientHashedId, request[0x04..0x18]);
        Assert.Equal(new byte[12], request[0x18..0x24]);
        Assert.Equal(ConsoleHashedId, request[0x24..0x38]);
        Assert.Equal(Hex("11112222"), request[0x44..0x48]);
        Assert.Equal(Hex("0102030405"), request[0x4B..0x50]);
        Assert.Equal(new byte[8], request[0x50..]);
    }

    [Fact]
    public void CheckResponse_EchoesRequestAndXorsSourceAddress()
    {
        var consoleRequest = PunchCheck.BuildRequest(Ids, Hex("aabbccddee"));

        var response = PunchCheck.BuildResponse(Ids, consoleRequest, new IPEndPoint(IPAddress.Parse("198.51.100.4"), 0x1234));

        Assert.True(PunchCheck.IsResponse(response));
        Assert.Equal(Hex("aabbccddee"), response[0x4B..0x50]);
        Assert.Equal(Hex("d7224626"), response[0x50..0x54]);
        Assert.Equal(Hex("0325"), response[0x54..0x56]);
    }

    [Fact]
    public async Task PunchSession_AcknowledgesEveryOffer()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var signaling = new FakeSignaling();
        await using var session = new PunchSession(signaling, AccountId, 0x1111, ClientHashedId);

        await signaling.FromConsoleAsync(new PunchMessage(PunchAction.Offer, 9, 0, ConsoleOffer(1)));

        var ack = PunchMessage.Parse(await signaling.ToConsoleAsync(timeout.Token))!;
        Assert.Equal(PunchAction.Result, ack.Action);
        Assert.Equal(9, ack.RequestId);
    }

    [Fact]
    public async Task PunchSession_HandsOutARepeatedOfferOnce()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var signaling = new FakeSignaling();
        await using var session = new PunchSession(signaling, AccountId, 0x1111, ClientHashedId);
        bool IsOffer(PunchMessage m) => m.Action == PunchAction.Offer;

        await signaling.FromConsoleAsync(new PunchMessage(PunchAction.Offer, 19, 0, ConsoleOffer(9303)));
        await signaling.FromConsoleAsync(new PunchMessage(PunchAction.Offer, 19, 0, ConsoleOffer(9303)));
        await signaling.FromConsoleAsync(new PunchMessage(PunchAction.Offer, 20, 0, ConsoleOffer(9296)));

        for (var i = 0; i < 3; i++)
            Assert.Equal(PunchAction.Result, PunchMessage.Parse(await signaling.ToConsoleAsync(timeout.Token))!.Action);
        Assert.Equal(19, (await session.WaitForAsync(IsOffer, TimeSpan.FromSeconds(5), "an offer", timeout.Token)).RequestId);
        Assert.Equal(20, (await session.WaitForAsync(IsOffer, TimeSpan.FromSeconds(5), "an offer", timeout.Token)).RequestId);
    }

    [Fact]
    public async Task PunchAsync_NegotiatesPathWithConsole()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var signaling = new FakeSignaling();
        await using var session = new PunchSession(signaling, AccountId, 0x1111, ClientHashedId);
        using var console = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var consolePort = ((IPEndPoint)console.Client.LocalEndPoint!).Port;
        var puncher = new PathPuncher([], () => IPAddress.Loopback);

        var punch = puncher.PunchAsync(session, timeout.Token);

        await signaling.FromConsoleAsync(new PunchMessage(PunchAction.Offer, 1, 0, ConsoleOffer(consolePort)));
        Assert.Equal(PunchAction.Result, PunchMessage.Parse(await signaling.ToConsoleAsync(timeout.Token))!.Action);
        var clientOffer = PunchMessage.Parse(await signaling.ToConsoleAsync(timeout.Token))!;
        Assert.Equal(PunchAction.Offer, clientOffer.Action);
        Assert.Equal(0x2222, clientOffer.Request!.PeerSid);
        var clientCandidate = Assert.Single(clientOffer.Request.Candidates);
        Assert.Equal(CandidateType.Local, clientCandidate.Type);
        await signaling.FromConsoleAsync(PunchMessage.Acknowledge(clientOffer.RequestId));

        var check = await console.ReceiveAsync(timeout.Token);
        Assert.True(PunchCheck.IsRequest(check.Buffer));
        Assert.Equal(clientCandidate.EndPoint, check.RemoteEndPoint);
        var consoleIds = new PunchIds(ConsoleHashedId, 0x2222, ClientHashedId, 0x1111);
        await console.SendAsync(PunchCheck.BuildRequest(consoleIds, Hex("0909090909")), check.RemoteEndPoint, timeout.Token);
        await console.SendAsync(PunchCheck.BuildResponse(consoleIds, check.Buffer, check.RemoteEndPoint), check.RemoteEndPoint, timeout.Token);

        var answer = await ReceiveResponseAsync(console, timeout.Token);
        Assert.Equal(Hex("0909090909"), answer[0x4B..0x50]);

        var clientAccept = PunchMessage.Parse(await signaling.ToConsoleAsync(timeout.Token))!;
        Assert.Equal(PunchAction.Accept, clientAccept.Action);
        var accepted = Assert.Single(clientAccept.Request!.Candidates);
        Assert.Equal(consolePort, accepted.Port);
        Assert.Equal(clientCandidate.EndPoint, new IPEndPoint(accepted.MappedAddress, accepted.MappedPort));
        await signaling.FromConsoleAsync(new PunchMessage(PunchAction.Accept, 2, 0, ConsoleOffer(consolePort)));
        var acceptAck = PunchMessage.Parse(await signaling.ToConsoleAsync(timeout.Token))!;
        Assert.Equal((PunchAction.Result, 2), (acceptAck.Action, acceptAck.RequestId));

        var path = await punch;
        using (path.Socket)
        {
            Assert.Equal(new IPEndPoint(IPAddress.Loopback, consolePort), path.Console);
            await path.Socket.SendAsync("after"u8.ToArray(), SocketFlags.None, timeout.Token);
            Assert.Equal("after"u8.ToArray(), (await console.ReceiveAsync(timeout.Token)).Buffer);
        }
    }

    private static ConnectionRequest ConsoleOffer(int port) =>
        new(0x2222, 0, 2, [new PunchCandidate(CandidateType.Local, new IPEndPoint(IPAddress.Loopback, port))], ConsoleHashedId);

    private static async Task<byte[]> ReceiveResponseAsync(UdpClient console, CancellationToken cancellationToken)
    {
        while (true)
        {
            var datagram = (await console.ReceiveAsync(cancellationToken)).Buffer;
            if (PunchCheck.IsResponse(datagram))
                return datagram;
        }
    }

    private sealed class FakeSignaling : IPunchSignaling
    {
        private readonly Channel<string> _fromConsole = Channel.CreateUnbounded<string>();
        private readonly Channel<string> _toConsole = Channel.CreateUnbounded<string>();

        public async Task SendAsync(string body, CancellationToken cancellationToken) =>
            await _toConsole.Writer.WriteAsync(body, cancellationToken);

        public async Task<string> ReceiveAsync(CancellationToken cancellationToken) =>
            await _fromConsole.Reader.ReadAsync(cancellationToken);

        public ValueTask FromConsoleAsync(PunchMessage message) =>
            _fromConsole.Writer.WriteAsync(message.Serialize(42));

        public ValueTask<string> ToConsoleAsync(CancellationToken cancellationToken) =>
            _toConsole.Reader.ReadAsync(cancellationToken);
    }
}
