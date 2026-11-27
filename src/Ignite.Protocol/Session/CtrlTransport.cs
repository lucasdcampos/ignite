using System.Buffers.Binary;
using System.Threading.Channels;
using Ignite.Protocol.Http;
using Ignite.Protocol.Rudp;

namespace Ignite.Protocol.Session;

/// <summary>Carries ctrl messages: TCP on a LAN, SCE RUDP on an internet connection.</summary>
internal interface ICtrlTransport : IAsyncDisposable
{
    Task SendAsync(ReadOnlyMemory<byte> messages, CancellationToken cancellationToken);

    /// <summary>Returns received bytes, which may split or join messages; empty when the console closed the channel.</summary>
    ValueTask<ReadOnlyMemory<byte>> ReceiveAsync(CancellationToken cancellationToken);
}

internal sealed class TcpCtrlTransport(RpHttpConnection connection) : ICtrlTransport
{
    private readonly byte[] _chunk = new byte[4096];
    private byte[] _pending = connection.TakePending();

    public async Task SendAsync(ReadOnlyMemory<byte> messages, CancellationToken cancellationToken) =>
        await connection.Stream.WriteAsync(messages, cancellationToken);

    public async ValueTask<ReadOnlyMemory<byte>> ReceiveAsync(CancellationToken cancellationToken)
    {
        if (_pending.Length > 0)
        {
            var pending = _pending;
            _pending = [];
            return pending;
        }

        var read = await connection.Stream.ReadAsync(_chunk, cancellationToken);
        return _chunk.AsMemory(0, read).ToArray();
    }

    public ValueTask DisposeAsync() => connection.DisposeAsync();
}

/// <summary>Ctrl messages in RUDP data frames (docs/protocol/17-rudp.md#ctrl-channel-over-rudp). Owns the channel.</summary>
internal sealed class RudpCtrlTransport(RudpChannel rudp, byte[] pending) : ICtrlTransport
{
    private const int MessageHeaderSize = 8;
    private const int UnknownSubtypeOffset = 4;
    private static readonly TimeSpan SilenceLimit = TimeSpan.FromSeconds(10);

    private byte[] _pending = pending;

    public Task SendAsync(ReadOnlyMemory<byte> messages, CancellationToken cancellationToken) =>
        rudp.SendDataAsync(messages, cancellationToken);

    public async ValueTask<ReadOnlyMemory<byte>> ReceiveAsync(CancellationToken cancellationToken)
    {
        if (_pending.Length > 0)
        {
            var pending = _pending;
            _pending = [];
            return pending;
        }

        while (true)
        {
            RudpFrame frame;
            using (var silence = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                silence.CancelAfter(SilenceLimit);
                try
                {
                    frame = await rudp.ReceiveAsync(silence.Token);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new TimeoutException("The console sent nothing on the ctrl path for 10 s.");
                }
                catch (ChannelClosedException)
                {
                    return ReadOnlyMemory<byte>.Empty;
                }
            }

            if (frame.Subtype == 0xC0)
                return ReadOnlyMemory<byte>.Empty;
            if (ExtractMessage(frame) is { } message)
                return message;
        }
    }

    public ValueTask DisposeAsync() => rudp.DisposeAsync();

    internal static byte[]? ExtractMessage(RudpFrame frame)
    {
        int offset = frame.Subtype switch
        {
            0x02 or 0x36 => 2,
            0x12 => 8,
            0x26 => 6,
            0x24 or 0xD0 or 0xA0 => -1,
            _ => UnknownSubtypeOffset,
        };
        if (offset < 0 || frame.Data.Length < offset + MessageHeaderSize)
            return null;

        var message = frame.Data.Span[offset..];
        var payloadSize = BinaryPrimitives.ReadUInt32BigEndian(message);
        return payloadSize == message.Length - MessageHeaderSize ? message.ToArray() : null;
    }
}
