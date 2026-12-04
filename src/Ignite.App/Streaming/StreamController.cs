using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Threading.Channels;
using Ignite.App.Audio;
using Ignite.App.Video;
using Ignite.Core.Consoles;
using Ignite.Core.Internet;
using Ignite.Core.Settings;
using Ignite.Media;
using Ignite.Protocol;
using Ignite.Protocol.Av;
using Ignite.Protocol.Crypto;
using Ignite.Protocol.Input;
using Ignite.Protocol.Session;
using Ignite.Protocol.Stream;
using Ignite.Psn;
using Ignite.Psn.RemotePlay;
using Ignite.Relay;
using Microsoft.Extensions.Logging;

namespace Ignite.App.Streaming;

internal enum StreamState
{
    Idle,
    Connecting,
    Streaming,
    Ended,
}

/// <param name="ShownFps">Pictures shown per second, interpolated ones included.</param>
internal sealed record StreamStatistics(
    double Fps,
    double VideoMbps,
    long FecRecoveries,
    string? Decoder,
    int Width,
    int Height,
    int? RttMs,
    SmoothMotionState SmoothMotion = SmoothMotionState.Off,
    double ShownFps = 0);

/// <summary>
/// Runs one Remote Play session: connects, decodes video on its own thread, plays audio and
/// forwards controller input. Console feedback for the gamepad is queued for the UI thread.
/// Instead of playing it can watch a friend's session that passes through this computer's relay
/// (docs/architecture.md#watching-a-shared-console).
/// </summary>
internal sealed class StreamController : IStreamSink, IAsyncDisposable
{
    // About 7 s were seen on a PS5 after a clean disconnect; the docs mention up to 15 s.
    private static readonly TimeSpan InUseTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan InUseRetryInterval = TimeSpan.FromSeconds(1);

    private readonly VideoPresenter _presenter;
    private readonly HapticsOutput _haptics;
    private readonly ILogger _logger;
    private readonly Channel<(ReadOnlyMemory<byte> Frame, ReadOnlyMemory<byte>? Header)> _frames =
        Channel.CreateBounded<(ReadOnlyMemory<byte>, ReadOnlyMemory<byte>?)>(new BoundedChannelOptions(8) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _stopLock = new();
    private Task? _stopping;
    private readonly Stopwatch _statsClock = Stopwatch.StartNew();
    private RemotePlaySession? _session;
    private SpectatorLink? _spectators;
    private IDisposable? _watch;
    private VideoDecoder? _decoder;
    private OpusAudioDecoder? _audioDecoder;
    private AudioOutput? _audio;
    private Task? _decodeLoop;
    private TaskCompletionSource<string?>? _passcodeRequest;
    private VideoCodecKind _codec;
    private bool _hardwareDecoding;
    private volatile bool _decodeOnRenderThread;
    private long _videoBytes;
    private long _fecRecoveries;
    private long _framesAtLastStats;
    private long _interpolatedAtLastStats;
    private long _bytesAtLastStats;
    private StreamStatistics? _statistics;

    public StreamController(VideoPresenter presenter, HapticsOutput haptics, ILogger logger)
    {
        _presenter = presenter;
        _haptics = haptics;
        _logger = logger;
    }

    public StreamState State { get; private set; }

    public string? Message { get; private set; }

    /// <summary>The settings this stream was started with.</summary>
    public AppSettings StartedWith { get; private set; } = new();

    public bool IsStopping => _stop.IsCancellationRequested;

    public bool PasscodeRequested => _passcodeRequest is { Task.IsCompleted: false };

    public bool PasscodeRetry { get; private set; }

    /// <summary>This computer only watches a friend's session: no input, and the friend chose the quality.</summary>
    public bool Watching { get; private set; }

    /// <summary>The computer sharing the console is watching this session.</summary>
    public bool Watched => _spectators?.Watched ?? false;

    /// <summary>Gamepad feedback from the console, applied by the UI thread.</summary>
    public ConcurrentQueue<Action<Input.GamepadInput>> GamepadFeedback { get; } = new();

    /// <param name="restart">The previous stream was ended to apply new settings.</param>
    public void Start(RpCryptTables tables, IPAddress address, StoredConsole console, AppSettings settings, bool dualSense, bool restart = false)
    {
        var options = Prepare(settings, dualSense, restart ? "Applying the new settings..." : $"Connecting to {console.Nickname}...");
        _logger.ConnectingLocally(console.Nickname, address, options);
        _ = Task.Run(() => ConnectAsync(
            token => ConnectRetry.WhileInUseAsync(
                retryToken => RemotePlaySession.ConnectAsync(tables, address, console.ToCredentials(), options, this, RequestPasscodeAsync, _logger, retryToken),
                InUseTimeout,
                InUseRetryInterval,
                () =>
                {
                    _logger.RetryingInUse();
                    Message = "Waiting for your PS5 to become available...";
                },
                token),
            options,
            address));
    }

    /// <summary>Connects to a console on another network through PSN (docs/architecture.md#internet-connection).</summary>
    public void StartOverInternet(InternetConnector connector, PsnConsole console, AppSettings settings, bool dualSense, bool restart = false)
    {
        var options = Prepare(settings, dualSense, restart ? "Applying the new settings..." : $"Connecting to {console.Name} over the internet...");
        _logger.Requested(options);
        _ = Task.Run(() => ConnectAsync(
            token => connector.ConnectAsync(console, options, this, RequestPasscodeAsync, step => Message = step, token),
            options,
            spectatorHost: null));
    }

    private StreamOptions Prepare(AppSettings settings, bool dualSense, string message)
    {
        State = StreamState.Connecting;
        Message = message;
        StartedWith = settings;
        _codec = settings.Quality.Codec == VideoCodec.H264 ? VideoCodecKind.H264 : VideoCodecKind.Hevc;
        _hardwareDecoding = settings.HardwareDecoding && VideoDecoder.SupportsHardware(_codec);
        return settings.Quality.ToStreamOptions(dualSense, settings.MaxReportedPacketLoss);
    }

    /// <summary>Shows a friend's session of the shared console, without taking part in it.</summary>
    public void Watch(IRelayedSession session, string consoleName, AppSettings settings)
    {
        _logger.Watching(session.Client);
        Watching = true;
        State = StreamState.Connecting;
        Message = $"Waiting for the picture from {consoleName}...";
        StartedWith = settings;
        _codec = session.Codec == VideoCodec.H264 ? VideoCodecKind.H264 : VideoCodecKind.Hevc;
        _hardwareDecoding = settings.HardwareDecoding && VideoDecoder.SupportsHardware(_codec);
        _watch = session.Watch(this);
        _ = Task.Run(() => WatchAsync(session));
    }

    public void AnswerPasscode(string? passcode) => _passcodeRequest?.TrySetResult(passcode);

    public void UpdateInput(in ControllerState state) => _session?.Stream.UpdateController(state);

    public StreamStatistics? Statistics()
    {
        var elapsed = _statsClock.Elapsed.TotalSeconds;
        if (elapsed >= 1 && (_session is not null || Watching))
        {
            var frames = _presenter.FramesPresented;
            var interpolated = _presenter.FramesInterpolated;
            var bytes = Interlocked.Read(ref _videoBytes);
            var (width, height) = _presenter.VideoSize;
            _statistics = new StreamStatistics(
                (frames - _framesAtLastStats) / elapsed,
                (bytes - _bytesAtLastStats) * 8 / elapsed / 1_000_000,
                Interlocked.Read(ref _fecRecoveries),
                DescribeDecoder(),
                width,
                height,
                _session?.Network.RttMilliseconds,
                _presenter.SmoothMotionState,
                (frames + interpolated - _framesAtLastStats - _interpolatedAtLastStats) / elapsed);
            _framesAtLastStats = frames;
            _interpolatedAtLastStats = interpolated;
            _bytesAtLastStats = bytes;
            _statsClock.Restart();
        }

        return _statistics;
    }

    /// <summary>Ends the session; safe to call several times and from any thread.</summary>
    public Task StopAsync()
    {
        lock (_stopLock)
            return _stopping ??= StopCoreAsync();
    }

    private async Task StopCoreAsync()
    {
        _passcodeRequest?.TrySetResult(null);
        await _stop.CancelAsync();
        _frames.Writer.TryComplete();
        _watch?.Dispose();
        _watch = null;
        // Closing the link first ends a watcher's view before the session goes away.
        if (_spectators is not null)
            await _spectators.DisposeAsync();
        _spectators = null;
        if (_session is not null)
            await _session.DisposeAsync();
        _session = null;
        if (_decodeLoop is not null)
            await _decodeLoop;
        if (State != StreamState.Ended)
        {
            // The user ended the stream: nothing to report.
            State = StreamState.Ended;
            Message = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _decoder?.Dispose();
        _audioDecoder?.Dispose();
        _audio?.Dispose();
        _stop.Dispose();
    }

    void IStreamSink.OnStreamInfo(IReadOnlyList<VideoStreamProfile> profiles, AudioFormat audio)
    {
        // Sharing the renderer's single-threaded device means decoding on the render thread.
        _decodeOnRenderThread = _hardwareDecoding && _presenter.SharedDevice != 0;
        _logger.StreamInfo(new AppLog.ProfileList(profiles), audio.Channels, audio.SampleRate);
        if (!_decodeOnRenderThread)
            _decoder = new VideoDecoder(_codec, new VideoDecoderOptions(_hardwareDecoding ? HardwareAcceleration.Auto : HardwareAcceleration.None));
        var channels = audio.Channels is >= 1 and <= 8 ? audio.Channels : 2;
        var sampleRate = audio.SampleRate > 0 ? audio.SampleRate : 48000;
        _audioDecoder = new OpusAudioDecoder(sampleRate, channels);
        _audio = new AudioOutput(sampleRate, channels);
        if (!_decodeOnRenderThread)
            _decodeLoop = Task.Factory.StartNew(DecodeLoop, TaskCreationOptions.LongRunning);
    }

    /// <summary>Called by the render loop: decodes queued frames when they stay on the GPU.</summary>
    public void DecodePending()
    {
        if (!_decodeOnRenderThread || _stop.IsCancellationRequested)
            return;
        _decoder ??= new VideoDecoder(_codec, new VideoDecoderOptions(HardwareAcceleration.Auto, _presenter.SharedDevice));
        while (_frames.Reader.TryRead(out var item))
            Decode(_decoder, item);
    }

    void IStreamSink.OnVideoFrame(ReadOnlyMemory<byte> frame, ReadOnlyMemory<byte>? streamHeader, bool recoveredWithFec)
    {
        if (Watching && State == StreamState.Connecting)
            State = StreamState.Streaming;
        Interlocked.Add(ref _videoBytes, frame.Length);
        if (recoveredWithFec)
            Interlocked.Increment(ref _fecRecoveries);
        _frames.Writer.TryWrite((frame, streamHeader));
    }

    void IStreamSink.OnAudioFrame(ReadOnlySpan<byte> frame, bool haptics)
    {
        if (haptics)
        {
            if (!Watching)
                _haptics.Play(frame);
            return;
        }
        if (_audioDecoder is null || _audio is null)
            return;
        _audio.Play(_audioDecoder.Decode(frame));
    }

    void IStreamSink.OnRumble(byte left, byte right) => GamepadFeedback.Enqueue(g =>
    {
        if (_haptics.Available)
            g.Rumble(0, 0);
        else
            g.Rumble(left, right);
    });

    void IStreamSink.OnTriggerEffects(TriggerEffect left, TriggerEffect right) =>
        GamepadFeedback.Enqueue(g => g.SetTriggerEffects(left, right));

    void IStreamSink.OnPadInfo(PadInfo info) => GamepadFeedback.Enqueue(g => g.SetLightbar(info.Red, info.Green, info.Blue));

    void IStreamSink.OnDisconnected(string reason)
    {
        _logger.Disconnected(reason);
        if (!IsStopping)
            Message = StreamEndMessages.ForDisconnect(reason);
    }

    /// <param name="spectatorHost">Where a sharing computer may listen for this stream; none over the internet.</param>
    private async Task ConnectAsync(Func<CancellationToken, Task<RemotePlaySession>> connect, StreamOptions options, IPAddress? spectatorHost)
    {
        try
        {
            _session = await connect(_stop.Token);
            _logger.Streaming(_session.Network.RttMilliseconds);
            State = StreamState.Streaming;
            Message = null;
            var stream = _session.Stream;
            if (spectatorHost is not null)
                _spectators = SpectatorLink.Start(new IPEndPoint(spectatorHost, SpectatorLink.Port), options.Codec, stream.ExportConsoleKey(), stream.RequestKeyFrameAsync);
            var reason = await _session.WaitForEndAsync();
            _logger.StreamEnded(reason);
            Message ??= StreamEndMessages.ForEnd(reason);
        }
        catch (OperationCanceledException)
        {
            _logger.Cancelled();
        }
        catch (Exception e) when (e is RemotePlayException or PsnException or HttpRequestException or IOException or System.Net.Sockets.SocketException or InvalidOperationException or System.Security.Cryptography.CryptographicException)
        {
            _logger.ConnectionFailed(e);
            Message = StreamEndMessages.ForFailure(e);
        }

        if (IsStopping)
            Message = null;
        State = StreamState.Ended;
        // Release the session right away so the console stops streaming and can accept the next one.
        await StopAsync();
    }

    private async Task WatchAsync(IRelayedSession session)
    {
        try
        {
            await session.Ended.WaitAsync(_stop.Token);
            Message ??= StreamEndMessages.WatchedStreamEnded;
        }
        catch (OperationCanceledException)
        {
        }

        if (IsStopping)
            Message = null;
        State = StreamState.Ended;
        await StopAsync();
    }

    private string DescribeDecoder() => _decoder switch
    {
        null => "starting",
        { KeepsFramesOnGpu: true } => $"{_decoder.HardwareDevice} (zero-copy)",
        { HardwareDevice: { } device } => $"{device} (copy-back)",
        _ => "software",
    };

    private Task<string?> RequestPasscodeAsync(bool previousAttemptFailed, CancellationToken cancellationToken)
    {
        PasscodeRetry = previousAttemptFailed;
        _passcodeRequest = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        cancellationToken.Register(() => _passcodeRequest.TrySetResult(null));
        return _passcodeRequest.Task;
    }

    private void DecodeLoop()
    {
        var reader = _frames.Reader;
        while (!_stop.IsCancellationRequested)
        {
            if (!reader.TryRead(out var item))
            {
                try
                {
                    if (!reader.WaitToReadAsync(_stop.Token).AsTask().GetAwaiter().GetResult())
                        return;
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                continue;
            }

            Decode(_decoder!, item);
        }
    }

    // A stream header comes only with the first frame of a profile, so joining them is rare.
    private void Decode(VideoDecoder decoder, (ReadOnlyMemory<byte> Frame, ReadOnlyMemory<byte>? Header) item)
    {
        if (item.Header is { } header)
            decoder.Decode([.. header.Span, .. item.Frame.Span], _presenter);
        else
            decoder.Decode(item.Frame.Span, _presenter);
    }
}
