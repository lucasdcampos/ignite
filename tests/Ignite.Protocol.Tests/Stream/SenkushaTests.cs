using System.Buffers.Binary;
using Google.Protobuf;
using Ignite.Protocol.Stream;
using Ignite.Protocol.Stream.Messages;
using Ignite.Protocol.Takion;
using Ignite.Protocol.Tests.Takion;
using static Ignite.Protocol.Stream.Messages.TakionMessage.Types;

namespace Ignite.Protocol.Tests.Stream;

public class SenkushaTests
{
    private const int IpUdpHeaderSize = 28;

    [Fact]
    public void BuildPing_UsesV7AudioLayout()
    {
        var ping = Senkusha.BuildPing(testIndex: 0, pingIndex: 3, tag: 0xCAFEBABE);

        Assert.Equal(0x224, ping.Length);
        Assert.Equal((byte)TakionPacketType.Audio, ping[0]);
        Assert.Equal(0xFF, ping[9]);
        var units = BinaryPrimitives.ReadUInt32BigEndian(ping.AsSpan(5));
        Assert.Equal(3u, units >> 21);
        Assert.Equal(0x7FFu, (units >> 10) & 0x7FF);
        Assert.Equal(0xCAFEBABEu, BinaryPrimitives.ReadUInt32BigEndian(ping.AsSpan(0x16)));
    }

    [Fact]
    public void BuildPing_PadsToTheRequestedSize()
    {
        var ping = Senkusha.BuildPing(testIndex: 0, pingIndex: 1, tag: 7, size: 1400);
        Assert.Equal(1400, ping.Length);
        Assert.Equal(7u, BinaryPrimitives.ReadUInt32BigEndian(ping.AsSpan(0x16)));
    }

    [Theory]
    [InlineData(1454, 1454, 1454)]
    [InlineData(1454, 1400, 1400)]
    [InlineData(1454, 1000, 1000)]
    [InlineData(1200, 1300, 1300)]
    [InlineData(1454, 577, 577)]
    public async Task SearchMtuAsync_FindsTheLargestWorkingSize(int start, int limit, int expected)
    {
        var (mtu, _, answered) = await Senkusha.SearchMtuAsync(start, size => Task.FromResult(size <= limit));
        Assert.Equal(expected, mtu);
        Assert.True(answered);
    }

    [Fact]
    public async Task SearchMtuAsync_RetriesLostProbes()
    {
        var tries = new Dictionary<int, int>();
        var (mtu, _, _) = await Senkusha.SearchMtuAsync(1454, size =>
        {
            tries[size] = tries.GetValueOrDefault(size) + 1;
            return Task.FromResult(tries[size] == 3);
        });
        Assert.Equal(1454, mtu);
    }

    [Fact]
    public async Task SearchMtuAsync_ReportsWhenNothingAnswered()
    {
        var (mtu, _, answered) = await Senkusha.SearchMtuAsync(1454, _ => Task.FromResult(false));
        Assert.Equal(576, mtu);
        Assert.False(answered);
    }

    [Fact]
    public async Task RunAsync_MeasuresRttAndKeepsDefaultsWhenTheConsoleIgnoresMtuTests()
    {
        var probe = await RunAgainstFakeConsoleAsync(new ConsoleBehavior(AnswersMtu: false));

        Assert.InRange(probe.RttMilliseconds, 1, 100);
        Assert.Equal(NetworkProbe.LanDefault.MtuIn, probe.MtuIn);
        Assert.Equal(NetworkProbe.LanDefault.MtuOut, probe.MtuOut);
    }

    [Fact]
    public async Task RunAsync_MeasuresMtuInBothDirections()
    {
        var probe = await RunAgainstFakeConsoleAsync(new ConsoleBehavior(AnswersMtu: true, MtuIn: 1400, MtuOut: 1300));

        Assert.Equal(1400, probe.MtuIn);
        Assert.Equal(1300, probe.MtuOut);
    }

    [Fact]
    public async Task RunAsync_UsesMtuInWhenTheConsoleDoesNotStartTheOutTest()
    {
        var probe = await RunAgainstFakeConsoleAsync(new ConsoleBehavior(AnswersMtu: true, MtuIn: 1400, ConfirmsClientMtu: false));

        Assert.Equal(1400, probe.MtuIn);
        Assert.Equal(1400, probe.MtuOut);
    }

    /// <param name="MtuIn">Largest MTU_COMMAND size the console's probe reaches the client with.</param>
    /// <param name="MtuOut">Largest client ping (as an IP packet) that reaches the console.</param>
    private sealed record ConsoleBehavior(bool AnswersMtu, int MtuIn = 1454, int MtuOut = 1454, bool ConfirmsClientMtu = true);

    private static async Task<NetworkProbe> RunAgainstFakeConsoleAsync(ConsoleBehavior behavior)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var console = new FakeTakionConsole();
        var clientMtuEnded = false;

        var consoleTask = Task.Run(async () =>
        {
            await console.AcceptAsync(timeout.Token);
            while (true)
            {
                var datagram = await console.ReceiveDatagramAsync(timeout.Token);
                if (TakionPackets.TypeOf(datagram) == TakionPacketType.Audio)
                {
                    if (datagram.Length + IpUdpHeaderSize <= behavior.MtuOut)
                    {
                        // A non-zero RTT keeps the derived probe timeout above CI scheduling jitter.
                        await Task.Delay(20, timeout.Token);
                        await console.SendAsync(datagram, timeout.Token);
                    }
                    continue;
                }

                if (!TakionPackets.TryParseControl(datagram, out var chunk) || chunk.Type != TakionChunkType.Data)
                    continue;
                var sequence = BinaryPrimitives.ReadUInt32BigEndian(chunk.Payload);
                var message = TakionMessage.Parser.ParseFrom(chunk.Payload[9..].ToArray());
                await console.AckAsync(sequence, timeout.Token);

                switch (message.Type)
                {
                    case PayloadType.Takionprotocolrequest:
                        Assert.Equal([9u], message.TakionProtocolRequest.SupportedTakionVersions);
                        await Reply(new TakionMessage { Type = PayloadType.Takionprotocolrequestack, TakionProtocolRequestAck = new() { TakionProtocolVersion = 9 } });
                        break;
                    case PayloadType.Big:
                        await Reply(new TakionMessage
                        {
                            Type = PayloadType.Bang,
                            BangPayload = new BangPayload { ServerVersion = 9, Token = 0, EncryptedKeyAccepted = true, VersionAccepted = true, SessionKey = "" },
                        });
                        break;
                    case PayloadType.Senkusha when message.SenkushaPayload.MtuCommand is { } mtu && behavior.AnswersMtu:
                        if (mtu.MtuReq <= behavior.MtuIn)
                            await console.SendAsync(MtuProbe((ushort)mtu.Id, (int)mtu.MtuReq), timeout.Token);
                        break;
                    case PayloadType.Senkusha when message.SenkushaPayload.ClientMtuCommand is { } client:
                        if (client.State && behavior.ConfirmsClientMtu)
                            await Reply(message);
                        if (!client.State)
                            clientMtuEnded = true;
                        break;
                    case PayloadType.Disconnect:
                        return;
                }
            }

            Task Reply(TakionMessage reply) => console.SendDataAsync(TakionDataType.Protobuf, reply.ToByteArray(), timeout.Token);
        });

        var probe = await Senkusha.RunAsync(console.EndPoint, timeout.Token);
        await consoleTask;
        Assert.Equal(behavior.AnswersMtu && behavior.ConfirmsClientMtu, clientMtuEnded);
        return probe;
    }

    /// <summary>The console's answer to MTU_COMMAND: a v7 video packet of the requested IP size.</summary>
    private static byte[] MtuProbe(ushort requestId, int size)
    {
        var datagram = new byte[size - IpUdpHeaderSize];
        datagram[0] = (byte)TakionPacketType.Video;
        BinaryPrimitives.WriteUInt16BigEndian(datagram.AsSpan(3), requestId);
        return datagram;
    }
}
