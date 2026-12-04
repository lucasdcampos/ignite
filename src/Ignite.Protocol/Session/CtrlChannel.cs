using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Ignite.Protocol.Crypto;
using Ignite.Protocol.Http;
using Ignite.Protocol.Rudp;

namespace Ignite.Protocol.Session;

/// <summary>
/// Provides the console login passcode. <c>previousAttemptFailed</c> is true when the console
/// rejected the last passcode. Returning null aborts the connection.
/// </summary>
public delegate Task<string?> LoginPasscodeProvider(bool previousAttemptFailed, CancellationToken cancellationToken);

/// <summary>
/// The long-lived ctrl channel (docs/protocol/06-ctrl.md): a TCP connection on a LAN, SCE
/// RUDP on the punched ctrl path of an internet connection (docs/protocol/17-rudp.md).
/// </summary>
public sealed class CtrlChannel : IAsyncDisposable
{
    public const int DefaultPort = 9295;

    private const int HeaderSize = 8;
    private const int MaxPayloadSize = 64 * 1024;
    private const byte SessionIdMarker = 0x4A;
    private const int MinSessionIdLength = 24;
    private const int MaxSessionIdLength = 78;
    private const ushort SwitchMessageType = 0x000D;
    private const int SwitchPayloadSize = 16;
    private static readonly TimeSpan ResponseTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan KeepAliveInterval = TimeSpan.FromMilliseconds(4950);
    private static readonly byte[] OsType = "Win10.0.0\0"u8.ToArray();

    private readonly ICtrlTransport _transport;
    private readonly RpCipher _cipher;
    private readonly bool _overInternet;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly TaskCompletionSource<string> _sessionId = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _switched = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _stop = new();
    private ulong _localCounter;
    private ulong _remoteCounter;
    private Task? _readLoop;
    private Task? _keepAlive;
    private LoginPasscodeProvider? _passcodeProvider;

    private CtrlChannel(ICtrlTransport transport, RpCipher cipher, ulong localCounter, bool overInternet)
    {
        _transport = transport;
        _cipher = cipher;
        _localCounter = localCounter;
        _overInternet = overInternet;
    }

    /// <summary>Console type from RP-Server-Type: 0 PS4, 1 PS4 Pro, 2 PS5.</summary>
    public int? ServerType { get; private set; }

    /// <summary>The content on screen cannot be streamed (RP-Prohibit); the console shows a blocked screen.</summary>
    public bool StreamingProhibited { get; private set; }

    /// <summary>The console reported that it cannot display the picture right now, or null before any report.</summary>
    public bool? DisplayBlocked { get; private set; }

    /// <summary>The console shows a blocked screen instead of the picture.</summary>
    public bool ScreenHidden => StreamingProhibited || DisplayBlocked == true;

    /// <summary>Completes when the console closes the channel or it fails.</summary>
    public Task Closed => _closed.Task;

    public static async Task<CtrlChannel> ConnectAsync(
        IPEndPoint console,
        ReadOnlyMemory<byte> registKey,
        RpCipher sessionCipher,
        SessionSecrets secrets,
        VideoCodec codec,
        CancellationToken cancellationToken = default)
    {
        var (request, localCounter) = BuildRequest(console, registKey.Span, sessionCipher, secrets, codec);

        for (var attempt = 0; ; attempt++)
        {
            var connection = await RpHttpConnection.ConnectAsync(console, cancellationToken);
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(ResponseTimeout);
                await connection.SendAsync(request, ReadOnlyMemory<byte>.Empty, timeout.Token);
                var response = await connection.ReadResponseAsync(timeout.Token);
                if (response.StatusCode != 200)
                    throw RemotePlayException.FromApplicationReason(response.ApplicationReason, "Ctrl connection");

                var channel = new CtrlChannel(new TcpCtrlTransport(connection), sessionCipher, localCounter, overInternet: false);
                channel.ApplyResponse(response);
                return channel;
            }
            catch (OperationCanceledException) when (attempt == 0 && !cancellationToken.IsCancellationRequested)
            {
                await connection.DisposeAsync();
            }
            catch
            {
                await connection.DisposeAsync();
                throw;
            }
        }
    }

    /// <summary>
    /// Opens the ctrl channel of an internet connection over <paramref name="rudp"/>, which it
    /// then owns; <paramref name="console"/> is the selected ctrl candidate.
    /// </summary>
    public static async Task<CtrlChannel> ConnectOverRudpAsync(
        RudpChannel rudp,
        IPEndPoint console,
        ReadOnlyMemory<byte> registKey,
        RpCipher sessionCipher,
        SessionSecrets secrets,
        VideoCodec codec,
        CancellationToken cancellationToken = default)
    {
        var (request, localCounter) = BuildRequest(console, registKey.Span, sessionCipher, secrets, codec);
        var (response, remainder) = RpHttpResponse.ParseWhole(await rudp.ExchangeAsync(Encoding.ASCII.GetBytes(request), keepOpen: true, cancellationToken));
        if (response.StatusCode != 200)
            throw RemotePlayException.FromApplicationReason(response.ApplicationReason, "Ctrl connection");

        // Over RUDP the PS5 expects the first ctrl message one counter later than over TCP.
        var channel = new CtrlChannel(new RudpCtrlTransport(rudp, remainder), sessionCipher, localCounter + 1, overInternet: true);
        channel.ApplyResponse(response);
        return channel;
    }

    /// <summary>
    /// Asks the console to start the stream connection on the data path of an internet
    /// connection, and waits for its acknowledgement (docs/protocol/17-rudp.md#switch-to-the-stream-connection).
    /// </summary>
    public async Task SwitchToStreamConnectionAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var message = new byte[HeaderSize + SwitchPayloadSize];
        BinaryPrimitives.WriteUInt32BigEndian(message, SwitchPayloadSize);
        BinaryPrimitives.WriteUInt16BigEndian(message.AsSpan(4), SwitchMessageType);
        RandomNumberGenerator.Fill(message.AsSpan(HeaderSize));
        await SendRawAsync(message, cancellationToken);
        try
        {
            await _switched.Task.WaitAsync(timeout, cancellationToken);
        }
        catch (TimeoutException)
        {
            throw new RemotePlayException(RemotePlayError.InvalidResponse, "The console did not acknowledge the switch to the stream connection.");
        }
    }

    /// <summary>
    /// Starts processing console messages and waits for the session id, answering login
    /// passcode requests through <paramref name="passcodeProvider"/>.
    /// </summary>
    public async Task<string> WaitForSessionIdAsync(
        LoginPasscodeProvider? passcodeProvider,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        _passcodeProvider = passcodeProvider;
        _readLoop ??= Task.Run(() => ReadLoopAsync(_stop.Token), CancellationToken.None);

        var completed = await Task.WhenAny(_sessionId.Task, _closed.Task, Task.Delay(timeout, cancellationToken));
        cancellationToken.ThrowIfCancellationRequested();
        if (completed == _sessionId.Task)
            return await _sessionId.Task;
        if (completed == _closed.Task)
        {
            await _closed.Task;
            throw new RemotePlayException(RemotePlayError.Disconnected, "The console closed the ctrl channel.");
        }

        return FallbackSessionId();
    }

    public Task SendAsync(CtrlMessageType type, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default) =>
        SendMessageAsync((ushort)type, payload, cancellationToken);

    public Task GoToRestAsync(CancellationToken cancellationToken = default) =>
        SendAsync(CtrlMessageType.GoToRest, ReadOnlyMemory<byte>.Empty, cancellationToken);

    public async Task EnableFeaturesAsync(bool dualSense, CancellationToken cancellationToken = default)
    {
        if (dualSense)
        {
            await SendAsync(CtrlMessageType.EnableDualSenseFeatures, new byte[] { 0x00, 0x40, 0x00 }, cancellationToken);
            await SendAsync(
                CtrlMessageType.DualSenseConnect,
                new byte[] { 0xA0, 0xAB, 0x51, 0xBD, 0xD1, 0x7E, 0x00, 0x00, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x00, 0x00, 0x00 },
                cancellationToken);
        }

        await SendAsync(CtrlMessageType.DisplayDevices, new byte[4], cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        await _transport.DisposeAsync();
        foreach (var task in new[] { _readLoop, _keepAlive })
        {
            if (task is null)
                continue;
            try
            {
                await task;
            }
            catch (Exception e) when (e is OperationCanceledException or IOException or ObjectDisposedException)
            {
            }
        }

        _stop.Dispose();
        _sendLock.Dispose();
    }

    internal static (string Request, ulong NextLocalCounter) BuildRequest(
        IPEndPoint console,
        ReadOnlySpan<byte> registKey,
        RpCipher cipher,
        SessionSecrets secrets,
        VideoCodec codec)
    {
        var auth = new byte[RpCipher.KeySize];
        registKey[..Math.Min(registKey.Length, auth.Length)].CopyTo(auth);

        var streamingType = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(streamingType, (uint)codec);

        string Encrypt(ulong counter, ReadOnlySpan<byte> value) => Convert.ToBase64String(cipher.Encrypt(counter, value));

        var request =
            "GET /sie/ps5/rp/sess/ctrl HTTP/1.1\r\n"
            + $"Host: {console.Address}:{console.Port.ToString(CultureInfo.InvariantCulture)}\r\n"
            + "User-Agent: remoteplay Windows\r\n"
            + "Connection: keep-alive\r\n"
            + "Content-Length: 0\r\n"
            + $"RP-Auth: {Encrypt(0, auth)}\r\n"
            + "RP-Version: 1.0\r\n"
            + $"RP-Did: {Encrypt(1, secrets.DeviceId)}\r\n"
            + "RP-ControllerType: 3\r\n"
            + "RP-ClientType: 11\r\n"
            + $"RP-OSType: {Encrypt(2, OsType)}\r\n"
            + "RP-ConPath: 1\r\n"
            + "RP-PadProcNo: 3\r\n"
            + $"RP-StartBitrate: {Encrypt(3, new byte[4])}\r\n"
            + $"RP-StreamingType: {Encrypt(4, streamingType)}\r\n"
            + "\r\n";
        return (request, 5);
    }

    internal static string? ParseSessionId(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 2 || payload[0] != SessionIdMarker)
            return null;
        var id = payload[1..];
        if (id.Length is < MinSessionIdLength or > MaxSessionIdLength)
            return null;
        foreach (var c in id)
        {
            if (!char.IsAsciiLetterOrDigit((char)c))
                return null;
        }

        return Encoding.ASCII.GetString(id);
    }

    private void ApplyResponse(RpHttpResponse response)
    {
        StreamingProhibited = response.Header("RP-Prohibit") == "1";

        var serverType = response.Header("RP-Server-Type");
        if (serverType is not null)
        {
            var encrypted = Convert.FromBase64String(serverType);
            ServerType = _cipher.Decrypt(_remoteCounter++, encrypted)[0];
        }
    }

    private async Task ReadLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            var buffer = new List<byte>();
            while (!cancellationToken.IsCancellationRequested)
            {
                var received = await _transport.ReceiveAsync(cancellationToken);
                if (received.IsEmpty)
                    break;
                buffer.AddRange(received.Span);
                while (TryTakeMessage(buffer, out var type, out var payload))
                    await HandleMessageAsync(type, payload, cancellationToken);
            }

            _closed.TrySetResult();
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            _closed.TrySetResult();
        }
        catch (Exception e)
        {
            _closed.TrySetException(e);
        }
    }

    private bool TryTakeMessage(List<byte> buffer, out ushort type, out byte[] payload)
    {
        type = 0;
        payload = [];
        if (buffer.Count < HeaderSize)
            return false;

        Span<byte> header = stackalloc byte[HeaderSize];
        for (var i = 0; i < HeaderSize; i++)
            header[i] = buffer[i];
        var size = BinaryPrimitives.ReadUInt32BigEndian(header);
        if (size > MaxPayloadSize)
            throw new InvalidDataException("Ctrl message is too large.");
        if (buffer.Count < HeaderSize + size)
            return false;

        type = BinaryPrimitives.ReadUInt16BigEndian(header[4..]);
        var encrypted = buffer.GetRange(HeaderSize, (int)size).ToArray();
        buffer.RemoveRange(0, HeaderSize + (int)size);
        payload = encrypted.Length == 0 ? encrypted : _cipher.Decrypt(_remoteCounter++, encrypted);
        return true;
    }

    private async Task HandleMessageAsync(ushort type, byte[] payload, CancellationToken cancellationToken)
    {
        switch ((CtrlMessageType)type)
        {
            case CtrlMessageType.SessionId:
                if (!_sessionId.Task.IsCompleted)
                    _sessionId.TrySetResult(ParseSessionId(payload) ?? FallbackSessionId());
                break;
            case CtrlMessageType.HeartbeatRequest:
                await SendAsync(CtrlMessageType.HeartbeatReply, ReadOnlyMemory<byte>.Empty, cancellationToken);
                if (_overInternet)
                    _keepAlive ??= Task.Run(() => KeepAliveAsync(cancellationToken), CancellationToken.None);
                break;
            case CtrlMessageType.SwitchToStreamConnection:
                _switched.TrySetResult();
                break;
            case CtrlMessageType.LoginPinRequest:
                await AnswerLoginAsync(previousAttemptFailed: false, cancellationToken);
                break;
            case CtrlMessageType.LoginResult when payload.Length > 0 && payload[0] != 0:
                await AnswerLoginAsync(previousAttemptFailed: true, cancellationToken);
                break;
            case CtrlMessageType.DisplayA when payload.Length > 0:
                DisplayBlocked = payload[0] == 1;
                break;
            case CtrlMessageType.DisplayB when payload.Length > 1:
                DisplayBlocked = payload[0] == 0x01 && payload[1] == 0xFF;
                break;
        }
    }

    private async Task AnswerLoginAsync(bool previousAttemptFailed, CancellationToken cancellationToken)
    {
        var passcode = _passcodeProvider is null ? null : await _passcodeProvider(previousAttemptFailed, cancellationToken);
        if (passcode is null)
        {
            _sessionId.TrySetException(new RemotePlayException(RemotePlayError.LoginFailed, "The console requires a login passcode."));
            return;
        }

        await SendAsync(CtrlMessageType.LoginPinReply, Encoding.ASCII.GetBytes(passcode), cancellationToken);
    }

    private async Task SendMessageAsync(ushort type, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        await _sendLock.WaitAsync(cancellationToken);
        try
        {
            var message = new byte[HeaderSize + payload.Length];
            BinaryPrimitives.WriteUInt32BigEndian(message, (uint)payload.Length);
            BinaryPrimitives.WriteUInt16BigEndian(message.AsSpan(4), type);
            if (!payload.IsEmpty)
            {
                var counter = _localCounter++;
                // Over RUDP the passcode reply reuses the previous counter value (docs/protocol/17-rudp.md).
                if (_overInternet && type == (ushort)CtrlMessageType.LoginPinReply)
                    counter--;
                _cipher.Encrypt(counter, payload.Span).CopyTo(message, HeaderSize);
            }

            await _transport.SendAsync(message, cancellationToken);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private async Task SendRawAsync(byte[] message, CancellationToken cancellationToken)
    {
        await _sendLock.WaitAsync(cancellationToken);
        try
        {
            await _transport.SendAsync(message, cancellationToken);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    // Over RUDP the console expects heartbeat replies even when it sends no requests.
    private async Task KeepAliveAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(KeepAliveInterval);
        while (await timer.WaitForNextTickAsync(cancellationToken))
            await SendAsync(CtrlMessageType.HeartbeatReply, ReadOnlyMemory<byte>.Empty, cancellationToken);
    }

    // The console accepts a locally generated id when it never sends one.
    private static string FallbackSessionId()
    {
        var seconds = (Environment.TickCount64 / 1000).ToString(CultureInfo.InvariantCulture);
        var random = Convert.ToBase64String(RandomNumberGenerator.GetBytes(48));
        return seconds + random;
    }
}
