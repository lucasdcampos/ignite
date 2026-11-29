using System.Buffers.Binary;
using System.Text;
using Ignite.Protocol.Rudp;
using static Ignite.Protocol.Tests.Support.TestBytes;

namespace Ignite.Protocol.Tests.Rudp;

public class RudpTests
{
    private const ushort InitialCounter = 0x1234;
    private const uint Tag = 0xA1B2C3D4;

    [Fact]
    public void Write_ProducesHeaderAndData()
    {
        var frame = new byte[RudpFrame.SizeOf(3)];
        RudpFrame.Write(frame, RudpFrameType.Data, [1, 2, 3]);

        Assert.Equal(Hex("c00b244f244f0230010203"), frame);
    }

    [Fact]
    public void Parse_SplitsFramesAndIgnoresOtherDatagrams()
    {
        var frames = RudpFrame.Parse(Hex("c00c244f244f203011112222c00a244f244f02303333"));

        Assert.Equal(2, frames.Count);
        Assert.Equal(RudpFrameType.SessionMessage, frames[0].Type);
        Assert.Equal(0x1111, frames[0].Counter);
        Assert.Equal(RudpFrameType.Data, frames[1].Type);
        Assert.Equal(0x3333, frames[1].Counter);
        Assert.Empty(RudpFrame.Parse(Hex("0600000011223344556677889900")));
    }

    [Fact]
    public void Acknowledgement_IsReadFromAckFrames()
    {
        var frame = RudpFrame.Parse(Hex("c00e244f244f2430000100050092"))[0];

        Assert.True(frame.HasAcknowledgement);
        Assert.Equal(5, frame.Acknowledged);
    }

    [Fact]
    public async Task ExchangeAsync_RunsHandshakeRequestAndFinish()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var console = new FakeRudpConsole();
        await using var channel = new RudpChannel(console.ConnectClient(), InitialCounter, Tag);
        var request = Encoding.ASCII.GetBytes("GET /sie/ps5/rp/sess/init HTTP/1.1\r\n\r\n");
        var response = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nRP-Nonce: x\r\n\r\n");

        var exchange = channel.ExchangeAsync(request, keepOpen: false, timeout.Token);

        var cookieRequest = await console.AcceptHandshakeAsync(timeout.Token);
        Assert.Equal(InitialCounter + 1, cookieRequest.Counter);
        Assert.Equal(Hex("0b0101000100a1b2c3d40582"), cookieRequest.Data[2..14].ToArray());
        Assert.Equal(FakeRudpConsole.Cookie, cookieRequest.Data[14..].ToArray());

        var frames = await console.ReceiveFramesAsync(timeout.Token);
        Assert.Equal([RudpFrameType.SessionMessage, RudpFrameType.Data], frames.Select(f => f.Type));
        Assert.Equal(InitialCounter + 2, frames[0].Counter);
        Assert.Equal(frames[0].Counter, frames[1].Counter);
        Assert.Equal(0x7002, BinaryPrimitives.ReadUInt16BigEndian(frames[0].Data.Span[2..]));
        Assert.Equal(request, frames[1].Data[2..].ToArray());

        await console.SendDataAsync(response, timeout.Token);
        var ack = await console.ReceiveAsync(RudpFrameType.Ack, timeout.Token);
        Assert.Equal(0x7003, BinaryPrimitives.ReadUInt16BigEndian(ack.Data.Span[2..]));
        Assert.Equal(Hex("0092"), ack.Data[4..].ToArray());
        await console.SendAsync(RudpFrameType.Finish, [], timeout.Token);

        Assert.Equal(response, await exchange);
    }

    [Fact]
    public async Task ExchangeAsync_KeepOpenLeavesLaterFramesForTheReader()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var console = new FakeRudpConsole();
        await using var channel = new RudpChannel(console.ConnectClient(), InitialCounter, Tag);

        var exchange = channel.ExchangeAsync("ctrl"u8.ToArray(), keepOpen: true, timeout.Token);
        await console.AnswerExchangeAsync("HTTP/1.1 200 OK\r\n\r\n"u8.ToArray(), finish: false, timeout.Token);
        await exchange;
        await console.SendDataAsync([9, 9], timeout.Token);

        var frame = await channel.ReceiveAsync(timeout.Token);
        Assert.Equal([9, 9], frame.Data[2..].ToArray());
    }

    [Fact]
    public async Task ExchangeAsync_AcceptsLowerCountersAfterANewHandshake()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var console = new FakeRudpConsole();
        await using var channel = new RudpChannel(console.ConnectClient(), InitialCounter, Tag);
        var first = channel.ExchangeAsync("rgst"u8.ToArray(), keepOpen: false, timeout.Token);
        await console.AnswerExchangeAsync("first"u8.ToArray(), finish: true, timeout.Token);
        await first;

        // Half the counter space below the first exchange, where a repeat would be.
        console.NextCounter = 0xF100;
        var second = channel.ExchangeAsync("init"u8.ToArray(), keepOpen: false, timeout.Token);
        await console.AnswerExchangeAsync("second"u8.ToArray(), finish: true, timeout.Token);

        Assert.Equal("second"u8.ToArray(), await second);
    }

    [Fact]
    public async Task ExchangeAsync_FailsWithoutConsole()
    {
        using var console = new FakeRudpConsole();
        await using var channel = new RudpChannel(console.ConnectClient(), InitialCounter, Tag);

        var e = await Assert.ThrowsAsync<RemotePlayException>(() => channel.ExchangeAsync("x"u8.ToArray(), keepOpen: false));
        Assert.Equal(RemotePlayError.ConsoleNotFound, e.Error);
    }

    [Fact]
    public async Task SendDataAsync_ResendsUntilAcknowledged()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var console = new FakeRudpConsole();
        await using var channel = new RudpChannel(console.ConnectClient(), InitialCounter, Tag);

        await channel.SendDataAsync("hello"u8.ToArray(), timeout.Token);
        var first = await console.ReceiveAsync(RudpFrameType.Data, timeout.Token);
        var resent = await console.ReceiveAsync(RudpFrameType.Data, timeout.Token);
        Assert.Equal(first.Data.ToArray(), resent.Data.ToArray());
        Assert.Equal(InitialCounter, first.Counter);

        await console.AcknowledgeAsync(InitialCounter + 1, timeout.Token);
        await channel.SendDataAsync("next"u8.ToArray(), timeout.Token);

        // From now on only the unacknowledged frame comes back.
        for (var i = 0; i < 3; i++)
        {
            var frame = await console.ReceiveAsync(RudpFrameType.Data, timeout.Token);
            Assert.Equal("next"u8.ToArray(), frame.Data[2..].ToArray());
        }
    }

    [Fact]
    public async Task ReceiveAsync_AcknowledgesDataAndDropsRepeats()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var console = new FakeRudpConsole();
        await using var channel = new RudpChannel(console.ConnectClient(), InitialCounter, Tag);
        await channel.SendDataAsync(new byte[] { 0 }, timeout.Token);
        await console.ReceiveAsync(RudpFrameType.Data, timeout.Token);

        await console.SendDataAsync(0x0100, [1], timeout.Token);
        var ack = await console.ReceiveAsync(RudpFrameType.Ack, timeout.Token);
        Assert.Equal(0x0101, BinaryPrimitives.ReadUInt16BigEndian(ack.Data.Span[2..]));
        await console.SendDataAsync(0x0100, [1], timeout.Token);
        await console.SendDataAsync(0x0101, [2], timeout.Token);

        Assert.Equal([1], (await channel.ReceiveAsync(timeout.Token)).Data[2..].ToArray());
        Assert.Equal([2], (await channel.ReceiveAsync(timeout.Token)).Data[2..].ToArray());
    }
}
