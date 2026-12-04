using System.Collections.Concurrent;
using System.Net;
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

/// <summary>
/// Runs one Remote Play session: connects, hands video to a <see cref="VideoPipeline"/>, plays
/// audio and forwards controller input. Console feedback for the gamepad is queued for the UI thread.
/// Instead of playing it can watch a friend's session that passes through this computer's relay
/// (docs/architecture.md#watching-a-shared-console).
/// </summary>
internal sealed class StreamController : IStreamSink, IAsyncDisposable
{
    // About 7 s were seen on a PS5 after a clean disconnect; the docs mention up to 15 s.
    private static readonly TimeSpan InUseTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan InUseRetryInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan RestTimeout = TimeSpan.FromSeconds(2);

    private readonly VideoPresenter _presenter;
    private readonly HapticsOutput _haptics;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _stopLock = new();
    private readonly StreamStatisticsSampler _statistics = new();
    private Task? _stopping;
    private RemotePlaySession? _session;
    private SpectatorLink? _spectators;
    private IDisposable? _watch;
    private volatile VideoPipeline? _video;
    private OpusAudioDecoder? _audioDecoder;
    private volatile AudioOutput? _audio;
    private TaskCompletionSource<string?>? _passcodeRequest;
    private VideoCodecKind _codec;
    private bool _hardwareDecoding;
    private volatile bool _restRequested;
    private volatile float _gain = 1;

    public StreamController(VideoPresenter presenter, HapticsOutput haptics, ILogger logger)
    {
        _presenter = presenter;
        _haptics = haptics;
        _logger = logger;
    }

    public StreamState State { get; private set; }

    public string? Message { get; private set; }

    /// <summary>The console being played or watched, for the connecting screen and the stream settings.</summary>
    public string ConsoleName { get; private set; } = "";

    /// <summary>The game audio's amplitude (<see cref="AudioOutput.Gain"/>); set by the render thread.</summary>
    public float Volume
    {
        get => _gain;
        set
        {
            _gain = value;
            _audio?.SetGain(value);
        }
    }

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

    /// <param name="status">What the connecting screen says instead of "Connecting...", for example on a restart.</param>
    public void Start(RpCryptTables tables, IPAddress address, StoredConsole console, AppSettings settings, bool dualSense, string? status = null)
    {
        var options = Prepare(console.Nickname, settings, dualSense, status ?? "Connecting...");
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
    public void StartOverInternet(InternetConnector connector, PsnConsole console, AppSettings settings, bool dualSense, string? status = null)
    {
        var options = Prepare(console.Name, settings, dualSense, status ?? "Connecting over the internet...");
        _logger.Requested(options);
        _ = Task.Run(() => ConnectAsync(
            token => connector.ConnectAsync(console, options, this, RequestPasscodeAsync, step => Message = step, token),
            options,
            spectatorHost: null));
    }

    private StreamOptions Prepare(string consoleName, AppSettings settings, bool dualSense, string message)
    {
        ConsoleName = consoleName;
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
        ConsoleName = consoleName;
        State = StreamState.Connecting;
        Message = "Waiting for your friend's picture...";
        StartedWith = settings;
        _codec = session.Codec == VideoCodec.H264 ? VideoCodecKind.H264 : VideoCodecKind.Hevc;
        _hardwareDecoding = settings.HardwareDecoding && VideoDecoder.SupportsHardware(_codec);
        _watch = session.Watch(this);
        _ = Task.Run(() => WatchAsync(session));
    }

    public void AnswerPasscode(string? passcode) => _passcodeRequest?.TrySetResult(passcode);

    public void UpdateInput(in ControllerState state) => _session?.Stream.UpdateController(state);

    public StreamStatistics? Statistics() => State == StreamState.Streaming
        ? _statistics.Sample(_presenter, _video?.Description, _session?.Network.RttMilliseconds, _session?.Stream.VideoPackets, _session?.Stream.FramesLost ?? 0)
        : null;

    /// <summary>The console shows a blocked screen instead of the picture (some apps and system screens).</summary>
    public bool ScreenHidden => _session?.Ctrl.ScreenHidden ?? false;

    /// <summary>The stream ended because nothing more arrived from the console, not because either side ended it.</summary>
    public bool LostConnection { get; private set; }

    /// <summary>Ends the session after asking the console to go to rest mode, like the official app's option on disconnect.</summary>
    public Task PutConsoleToRestAsync()
    {
        _restRequested = true;
        return StopAsync();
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
        _watch?.Dispose();
        _watch = null;
        // Closing the link first ends a watcher's view before the session goes away.
        if (_spectators is not null)
            await _spectators.DisposeAsync();
        _spectators = null;
        if (_session is not null && _restRequested)
            await SendToRestAsync(_session);
        if (_session is not null)
            await _session.DisposeAsync();
        _session = null;
        if (_video is not null)
            await _video.StopAsync();
        if (State != StreamState.Ended)
        {
            // The user ended the stream: nothing to report.
            State = StreamState.Ended;
            Message = null;
        }
    }

    /// <summary>Ends the session and frees its decoders. Call on the render thread.</summary>
    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _video?.Dispose();
        _audioDecoder?.Dispose();
        _audio?.Dispose();
        _stop.Dispose();
    }

    void IStreamSink.OnStreamInfo(IReadOnlyList<VideoStreamProfile> profiles, AudioFormat audio)
    {
        _logger.StreamInfo(new AppLog.ProfileList(profiles), audio.Channels, audio.SampleRate);
        var channels = audio.Channels is >= 1 and <= 8 ? audio.Channels : 2;
        var sampleRate = audio.SampleRate > 0 ? audio.SampleRate : 48000;
        _audioDecoder = new OpusAudioDecoder(sampleRate, channels);
        _audio = new AudioOutput(sampleRate, channels, _gain);
        _video = new VideoPipeline(_presenter, _codec, _hardwareDecoding);
    }

    /// <summary>Called by the render loop: decodes queued frames when they stay on the GPU.</summary>
    public void DecodePending() => _video?.DecodePending();

    void IStreamSink.OnVideoFrame(ReadOnlyMemory<byte> frame, ReadOnlyMemory<byte>? streamHeader, bool recoveredWithFec)
    {
        if (Watching && State == StreamState.Connecting)
            State = StreamState.Streaming;
        _statistics.RecordFrame(frame.Length, recoveredWithFec);
        _video?.Enqueue(frame, streamHeader);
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
            LostConnection = !IsStopping && reason.StartsWith(StreamConnection.ConnectionLostReason, StringComparison.Ordinal);
            Message ??= StreamEndMessages.ForEnd(reason);
        }
        catch (OperationCanceledException)
        {
            _logger.Cancelled();
        }
        catch (Exception e) when (ExpectedFailure.Matches(e))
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

    private async Task SendToRestAsync(RemotePlaySession session)
    {
        try
        {
            using var timeout = new CancellationTokenSource(RestTimeout);
            await session.Ctrl.GoToRestAsync(timeout.Token);
            _logger.SentToRest();
        }
        catch (Exception e) when (e is OperationCanceledException || ExpectedFailure.Matches(e))
        {
            _logger.RestFailed(e);
        }
    }

    private Task<string?> RequestPasscodeAsync(bool previousAttemptFailed, CancellationToken cancellationToken)
    {
        PasscodeRetry = previousAttemptFailed;
        _passcodeRequest = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        cancellationToken.Register(() => _passcodeRequest.TrySetResult(null));
        return _passcodeRequest.Task;
    }
}
