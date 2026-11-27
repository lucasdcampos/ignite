using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Ignite.Protocol.Crypto;
using Ignite.Protocol.Http;
using Ignite.Protocol.Registration;
using Ignite.Protocol.Rudp;
using Ignite.Protocol.Session;
using Ignite.Protocol.Takion;
using Ignite.Protocol.Tests.Support;
using Ignite.Protocol.Tests.Takion;
using static Ignite.Protocol.Tests.Support.TestBytes;

namespace Ignite.Protocol.Tests.Rudp;

/// <summary>The exchanges of an internet connection over SCE RUDP (docs/protocol/17-rudp.md).</summary>
public class InternetSessionTests
{
    private const string ValidSessionId = "ABCDEFGHIJKLMNOPQRSTUVWXyz0123";
    private static readonly byte[] RegistKey = Encoding.ASCII.GetBytes("1a2b3c4d\0\0\0\0\0\0\0\0");
    private static readonly byte[] Nonce = Sequence(16, i => 0xF0 - (i * 5));
    private static readonly byte[] Morning = Sequence(16, i => (i * 13) + 3);
    private static readonly IPEndPoint SelectedConsole = new(IPAddress.Parse("198.51.100.4"), 61234);

    [Fact]
    public async Task RequestNonceAsync_OverRudpUsesSelectedCandidateAsHost()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var console = new FakeRudpConsole();
        await using var rudp = new RudpChannel(console.ConnectClient());

        var nonce = SessionRequest.RequestNonceAsync(rudp, SelectedConsole, RegistKey, timeout.Token);
        var request = await console.AnswerExchangeAsync(
            Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nRP-Nonce: {Convert.ToBase64String(Nonce)}\r\n\r\n"), finish: true, timeout.Token);

        Assert.Equal(Nonce, await nonce);
        Assert.Contains("Host: 198.51.100.4:61234\r\n", Encoding.ASCII.GetString(request), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RegisterOverPsnAsync_SendsPsnPayloadAndReadsCredentials()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var console = new FakeRudpConsole();
        await using var rudp = new RudpChannel(console.ConnectClient());
        var ambassador = Sequence(16, i => i);
        var keys = new PsnRegistrationKeys(Sequence(16, i => 0x10 + i), Sequence(16, i => 0x20 + i), Sequence(16, i => 0x30 + i));
        var account = PsnAccountId.FromBase64("AAECAwQFBgc=");
        var client = new RegistrationClient(TestTables.Value, RegistrationClient.DefaultPort, () => ambassador);

        using var consoleCipher = RpCipher.ForPsnRegistration(TestTables.Value, ambassador, keyOffset: 1, keys);
        var body = consoleCipher.Encrypt(0, Encoding.ASCII.GetBytes(
            "PS5-Mac: 0123456789ab\r\nPS5-RegistKey: 3161326233633464\r\nRP-KeyType: 2\r\nRP-Key: 00112233445566778899aabbccddeeff\r\n"));
        var registration = client.RegisterOverPsnAsync(rudp, account, keys, IPAddress.Parse("192.168.1.20"), timeout.Token);
        var request = await console.AnswerExchangeAsync(
            [.. Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\n\r\n"), .. body], finish: true, timeout.Token);

        var registered = await registration;
        Assert.Equal(Hex("00112233445566778899aabbccddeeff"), registered.RpKey);
        Assert.Equal("1a2b3c4d", Encoding.ASCII.GetString(registered.RegistKey).TrimEnd('\0'));
        var headEnd = RpHttpResponse.FindHeaderEnd(request);
        Assert.Contains("HOST: 192.168.1.20\r\n", Encoding.ASCII.GetString(request, 0, headEnd), StringComparison.Ordinal);
        Assert.Equal(RegistrationMessages.BuildPsnPayload(TestTables.Value, ambassador, account, keys).Payload, request[headEnd..]);
    }

    [Fact]
    public async Task CtrlOverRudp_StartsOneCounterLaterAndSwitchesToStream()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var console = new FakeRudpConsole();
        var rudp = new RudpChannel(console.ConnectClient());
        var secrets = SessionSecrets.Generate();
        using var clientCipher = RpCipher.ForSession(TestTables.Value, Nonce, Morning);
        using var consoleCipher = RpCipher.ForSession(TestTables.Value, Nonce, Morning);
        var serverType = new byte[16];
        serverType[0] = 2;

        var connect = CtrlChannel.ConnectOverRudpAsync(rudp, SelectedConsole, RegistKey, clientCipher, secrets, VideoCodec.Hevc, timeout.Token);
        var request = await console.AnswerExchangeAsync(Encoding.ASCII.GetBytes(
            $"HTTP/1.1 200 OK\r\nRP-Server-Type: {Convert.ToBase64String(consoleCipher.Encrypt(0, serverType))}\r\n\r\n"), finish: false, timeout.Token);
        await using var ctrl = await connect;
        Assert.Equal(2, ctrl.ServerType);
        Assert.StartsWith("GET /sie/ps5/rp/sess/ctrl HTTP/1.1\r\nHost: 198.51.100.4:61234\r\n", Encoding.ASCII.GetString(request), StringComparison.Ordinal);

        await console.SendDataAsync(Message(CtrlMessageType.HeartbeatRequest, []), timeout.Token);
        await console.SendDataAsync(Message(CtrlMessageType.SessionId, consoleCipher.Encrypt(1, Encoding.ASCII.GetBytes("J" + ValidSessionId))), timeout.Token);
        Assert.Equal(ValidSessionId, await ctrl.WaitForSessionIdAsync(null, TimeSpan.FromSeconds(5), timeout.Token));
        Assert.Equal((ushort)CtrlMessageType.HeartbeatReply, MessageType(await ReceiveMessageAsync(console, timeout.Token)));

        await ctrl.EnableFeaturesAsync(dualSense: false, timeout.Token);
        var displayDevices = await ReceiveMessageAsync(console, timeout.Token);
        Assert.Equal((ushort)CtrlMessageType.DisplayDevices, MessageType(displayDevices));
        Assert.Equal(new byte[4], consoleCipher.Decrypt(6, displayDevices.AsSpan(8)));

        var switching = ctrl.SwitchToStreamConnectionAsync(TimeSpan.FromSeconds(5), timeout.Token);
        var switchMessage = await ReceiveMessageAsync(console, timeout.Token);
        Assert.Equal(Hex("00000010000d0000"), switchMessage[..8]);
        Assert.Equal(24, switchMessage.Length);
        await console.SendDataAsync(Message(CtrlMessageType.SwitchToStreamConnection, []), timeout.Token);
        await switching;
    }

    [Theory]
    [InlineData(RudpFrameType.Data, 2)]
    [InlineData(0x1230, 8)]
    [InlineData(0x2630, 6)]
    [InlineData(0x3630, 2)]
    [InlineData(0x4230, 4)]
    public void ExtractMessage_ReadsCtrlMessageAtTheSubtypeOffset(ushort type, int offset)
    {
        var message = Message(CtrlMessageType.SessionId, [1, 2, 3]);
        var data = new byte[offset + message.Length];
        message.CopyTo(data, offset);

        Assert.Equal(message, RudpCtrlTransport.ExtractMessage(new RudpFrame(type, data)));
        Assert.Null(RudpCtrlTransport.ExtractMessage(new RudpFrame(type, data.AsMemory(0, data.Length - 1))));
        Assert.Null(RudpCtrlTransport.ExtractMessage(new RudpFrame(RudpFrameType.Ack, data)));
    }

    [Fact]
    public async Task Takion_LeavesSharedSocketOpen()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var console = new FakeTakionConsole();
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        await socket.ConnectAsync(console.EndPoint, timeout.Token);

        var accept = console.AcceptAsync(timeout.Token);
        var takion = await TakionConnection.ConnectAsync(socket, ownsSocket: false, new NullHandler(), dontFragment: true, encrypted: false, timeout.Token);
        await accept;
        await takion.DisposeAsync();

        await socket.SendAsync("still open"u8.ToArray(), SocketFlags.None, timeout.Token);
        Assert.Equal("still open"u8.ToArray(), await console.ReceiveDatagramAsync(timeout.Token));
    }

    private static byte[] Message(CtrlMessageType type, byte[] encryptedPayload)
    {
        var message = new byte[8 + encryptedPayload.Length];
        BinaryPrimitives.WriteUInt32BigEndian(message, (uint)encryptedPayload.Length);
        BinaryPrimitives.WriteUInt16BigEndian(message.AsSpan(4), (ushort)type);
        encryptedPayload.CopyTo(message, 8);
        return message;
    }

    private static ushort MessageType(byte[] message) => BinaryPrimitives.ReadUInt16BigEndian(message.AsSpan(4));

    private static async Task<byte[]> ReceiveMessageAsync(FakeRudpConsole console, CancellationToken cancellationToken)
    {
        var frame = await console.ReceiveAsync(RudpFrameType.Data, cancellationToken);
        await console.AcknowledgeAsync((ushort)(frame.Counter + 1), cancellationToken);
        return frame.Data[2..].ToArray();
    }

    private sealed class NullHandler : ITakionHandler
    {
        public void OnData(TakionDataType type, ReadOnlySpan<byte> data)
        {
        }

        public void OnAvPacket(ReadOnlySpan<byte> datagram, ulong keyPos)
        {
        }

        public void OnClosed(Exception? exception)
        {
        }
    }
}
