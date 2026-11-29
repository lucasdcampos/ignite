using System.Buffers.Binary;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading.Channels;

namespace Ignite.Protocol.Rudp;

/// <summary>
/// SCE RUDP over the punched ctrl path: handshakes, HTTP-like exchanges and reliable data
/// frames for the ctrl channel (docs/protocol/17-rudp.md).
/// </summary>
public sealed class RudpChannel : IAsyncDisposable
{
    private const int MaxDatagramSize = 2048;
    private const int Attempts = 3;
    private const int MaxResends = 25;
    private const byte CookieResponseSubtype = 0xA0;
    private static readonly byte[] HandshakeMiddle = [0x0B, 0x01, 0x01, 0x00, 0x01, 0x00];
    private static readonly byte[] HandshakeEnd = [0x05, 0x82];
    private static readonly byte[] AckTrailer = [0x00, 0x92];
    private static readonly TimeSpan ResponseTimeout = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan ResendInterval = TimeSpan.FromMilliseconds(400);

    private readonly Socket _socket;
    private readonly uint _tag;
    private readonly Lock _lock = new();
    private readonly Dictionary<ushort, PendingFrame> _unacknowledged = [];
    private readonly Channel<RudpFrame> _incoming = Channel.CreateUnbounded<RudpFrame>(new UnboundedChannelOptions { SingleReader = true });
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _receiveLoop;
    private readonly Task _resendLoop;
    private ushort _localCounter;
    private ushort _remoteCounter;
    private ushort? _lastDelivered;

    /// <summary>Takes ownership of <paramref name="socket"/>, which must be connected to the console.</summary>
    public RudpChannel(Socket socket)
        : this(socket, (ushort)RandomNumberGenerator.GetInt32(0x01FF, 0x5FFF), (uint)RandomNumberGenerator.GetInt32(int.MinValue, int.MaxValue))
    {
    }

    internal RudpChannel(Socket socket, ushort initialCounter, uint tag)
    {
        _socket = socket;
        _localCounter = initialCounter;
        _tag = tag;
        _receiveLoop = Task.Run(() => ReceiveLoopAsync(_stop.Token));
        _resendLoop = Task.Run(() => ResendLoopAsync(_stop.Token));
    }

    /// <summary>
    /// Sends an HTTP-like request after a handshake and returns the whole response (header block
    /// and body). Unless <paramref name="keepOpen"/> is set, waits for the console to finish.
    /// </summary>
    public async Task<byte[]> ExchangeAsync(ReadOnlyMemory<byte> request, bool keepOpen, CancellationToken cancellationToken = default)
    {
        var initResponse = await SendUntilAsync(
            () => BuildHandshake(RudpFrameType.InitRequest, ReadOnlySpan<byte>.Empty),
            frame => frame.Subtype == 0xD0 && frame.Data.Length >= 8,
            "INIT response",
            cancellationToken);
        var cookie = initResponse.Data[8..].ToArray();
        await SendUntilAsync(
            () => BuildHandshake(RudpFrameType.CookieRequest, cookie),
            frame => frame.Subtype == CookieResponseSubtype && frame.HasCounter,
            "COOKIE response",
            cancellationToken);

        var response = await SendUntilAsync(
            () => BuildRequest(request.Span),
            frame => (frame.Subtype & 0x0F) is 0x02 or 0x06 && frame.HasCounter,
            "response",
            cancellationToken);

        if (keepOpen)
            await SendRawAsync(BuildAck(), cancellationToken);
        else
            await TryFinishAsync(cancellationToken);
        return response.Data[2..].ToArray();
    }

    /// <summary>Sends a data frame and resends it until the console acknowledges it.</summary>
    public async Task SendDataAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
    {
        byte[] datagram;
        lock (_lock)
        {
            var counter = TakeCounter();
            datagram = BuildData(counter, payload.Span);
            _unacknowledged[(ushort)(counter + 1)] = new PendingFrame(datagram, Environment.TickCount64);
        }

        await SendRawAsync(datagram, cancellationToken);
    }

    /// <summary>Returns the next frame from the console that is not part of a handshake or exchange.</summary>
    public ValueTask<RudpFrame> ReceiveAsync(CancellationToken cancellationToken = default) =>
        _incoming.Reader.ReadAsync(cancellationToken);

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _socket.Dispose();
        foreach (var task in new[] { _receiveLoop, _resendLoop })
        {
            try
            {
                await task;
            }
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or SocketException)
            {
            }
        }

        _stop.Dispose();
    }

    private async Task<RudpFrame> SendUntilAsync(Func<byte[]> build, Func<RudpFrame, bool> expected, string what, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < Attempts; attempt++)
        {
            await SendRawAsync(build(), cancellationToken);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(ResponseTimeout);
            try
            {
                while (true)
                {
                    var frame = await _incoming.Reader.ReadAsync(timeout.Token);
                    if (expected(frame))
                        return frame;
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
            }
            catch (ChannelClosedException)
            {
                break;
            }
        }

        throw new RemotePlayException(RemotePlayError.ConsoleNotFound, $"No RUDP {what} from the console.");
    }

    // A missing FINISH does not make the exchange fail: the response already arrived.
    private async Task TryFinishAsync(CancellationToken cancellationToken)
    {
        try
        {
            await SendUntilAsync(BuildAck, frame => frame.Subtype == 0xC0, "FINISH", cancellationToken);
        }
        catch (RemotePlayException)
        {
        }
    }

    private async Task ReceiveLoopAsync(CancellationToken cancellationToken)
    {
        var buffer = new byte[MaxDatagramSize];
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                int received;
                try
                {
                    received = await _socket.ReceiveAsync(buffer, SocketFlags.None, cancellationToken);
                }
                catch (SocketException e) when (e.SocketErrorCode == SocketError.ConnectionReset)
                {
                    continue;
                }

                foreach (var frame in RudpFrame.Parse(buffer.AsMemory(0, received).ToArray()))
                    await HandleFrameAsync(frame, cancellationToken);
            }
        }
        finally
        {
            _incoming.Writer.TryComplete();
        }
    }

    private async Task HandleFrameAsync(RudpFrame frame, CancellationToken cancellationToken)
    {
        bool deliver;
        lock (_lock)
        {
            // The console starts a new counter on every handshake, so data from an earlier
            // exchange says nothing about repeats in this one.
            if (frame.Subtype == CookieResponseSubtype)
                _lastDelivered = null;
            if (frame.HasCounter)
                _remoteCounter = (ushort)(frame.Counter + 1);
            if (frame.HasAcknowledgement)
                Acknowledge(frame.Acknowledged);
            deliver = !IsRepeatedData(frame);
        }

        if (NeedsAcknowledgement(frame))
            await SendRawAsync(BuildAck(), cancellationToken);
        if (deliver)
            await _incoming.Writer.WriteAsync(frame, cancellationToken);
    }

    // The console resends data frames it believes lost; delivering one twice would desync the
    // ctrl cipher counter.
    private bool IsRepeatedData(RudpFrame frame)
    {
        if (!CarriesData(frame) || !frame.HasCounter)
            return false;
        if (_lastDelivered is { } last && (short)(frame.Counter - last) <= 0)
            return true;
        _lastDelivered = frame.Counter;
        return false;
    }

    private static bool CarriesData(RudpFrame frame) => (frame.Subtype & 0x0F) is 0x02 or 0x06;

    private static bool NeedsAcknowledgement(RudpFrame frame) =>
        frame.HasCounter && frame.Subtype is not (0x24 or 0xC0 or 0xD0 or CookieResponseSubtype);

    private void Acknowledge(ushort acknowledged)
    {
        foreach (var counter in _unacknowledged.Keys.ToList())
        {
            if ((short)(counter - acknowledged) <= 0)
                _unacknowledged.Remove(counter);
        }
    }

    private async Task ResendLoopAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(ResendInterval / 2);
        while (await timer.WaitForNextTickAsync(cancellationToken))
        {
            var now = Environment.TickCount64;
            List<byte[]> due = [];
            lock (_lock)
            {
                foreach (var (counter, pending) in _unacknowledged.ToList())
                {
                    if (now - pending.LastSent < (long)ResendInterval.TotalMilliseconds)
                        continue;
                    if (pending.Resends >= MaxResends)
                    {
                        _unacknowledged.Remove(counter);
                        continue;
                    }

                    _unacknowledged[counter] = pending with { LastSent = now, Resends = pending.Resends + 1 };
                    due.Add(pending.Datagram);
                }
            }

            foreach (var datagram in due)
                await SendRawAsync(datagram, cancellationToken);
        }
    }

    private async Task SendRawAsync(byte[] datagram, CancellationToken cancellationToken) =>
        await _socket.SendAsync(datagram, SocketFlags.None, cancellationToken);

    private ushort TakeCounter() => _localCounter++;

    private byte[] BuildHandshake(ushort type, ReadOnlySpan<byte> cookie)
    {
        Span<byte> data = stackalloc byte[14 + cookie.Length];
        lock (_lock)
            BinaryPrimitives.WriteUInt16BigEndian(data, TakeCounter());
        HandshakeMiddle.CopyTo(data[2..]);
        BinaryPrimitives.WriteUInt32BigEndian(data[8..], _tag);
        HandshakeEnd.CopyTo(data[12..]);
        cookie.CopyTo(data[14..]);
        return Frame(type, data);
    }

    private byte[] BuildRequest(ReadOnlySpan<byte> request)
    {
        ushort counter;
        ushort remote;
        lock (_lock)
        {
            counter = TakeCounter();
            remote = _remoteCounter;
        }

        Span<byte> header = stackalloc byte[4];
        BinaryPrimitives.WriteUInt16BigEndian(header, counter);
        BinaryPrimitives.WriteUInt16BigEndian(header[2..], remote);
        var datagram = new byte[RudpFrame.SizeOf(header.Length) + RudpFrame.SizeOf(2 + request.Length)];
        var written = RudpFrame.Write(datagram, RudpFrameType.SessionMessage, header);
        RudpFrame.Write(datagram.AsSpan(written), RudpFrameType.Data, WithCounter(counter, request));
        return datagram;
    }

    private byte[] BuildAck()
    {
        Span<byte> data = stackalloc byte[6];
        lock (_lock)
        {
            BinaryPrimitives.WriteUInt16BigEndian(data, _localCounter);
            BinaryPrimitives.WriteUInt16BigEndian(data[2..], _remoteCounter);
        }

        AckTrailer.CopyTo(data[4..]);
        return Frame(RudpFrameType.Ack, data);
    }

    private static byte[] BuildData(ushort counter, ReadOnlySpan<byte> payload) =>
        Frame(RudpFrameType.Data, WithCounter(counter, payload));

    private static byte[] WithCounter(ushort counter, ReadOnlySpan<byte> payload)
    {
        var data = new byte[2 + payload.Length];
        BinaryPrimitives.WriteUInt16BigEndian(data, counter);
        payload.CopyTo(data.AsSpan(2));
        return data;
    }

    private static byte[] Frame(ushort type, ReadOnlySpan<byte> data)
    {
        var frame = new byte[RudpFrame.SizeOf(data.Length)];
        RudpFrame.Write(frame, type, data);
        return frame;
    }

    private readonly record struct PendingFrame(byte[] Datagram, long LastSent, int Resends = 0);
}
