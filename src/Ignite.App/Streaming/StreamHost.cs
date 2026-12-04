using Ignite.App.Audio;
using Ignite.App.Input;
using Ignite.App.Video;
using Ignite.Core.Consoles;
using Ignite.Protocol.Input;
using Ignite.Psn.RemotePlay;
using Ignite.Relay;
using Microsoft.Extensions.Logging;

namespace Ignite.App.Streaming;

/// <summary>
/// Owns the current stream: starts, restarts and ends it, and does its share of every frame on
/// the render thread (decoding, presenting, gamepad feedback and input).
/// </summary>
internal sealed class StreamHost : IAsyncDisposable
{
    private readonly AppServices _services;
    private readonly VideoPresenter _presenter;
    private readonly GamepadInput _gamepad;
    private readonly HapticsOutput _haptics;

    // Connects the console being played again, to apply new settings; null while watching.
    private Action<StreamController, bool>? _connect;

    public StreamHost(AppServices services, VideoPresenter presenter, GamepadInput gamepad, HapticsOutput haptics)
    {
        _services = services;
        _presenter = presenter;
        _gamepad = gamepad;
        _haptics = haptics;
    }

    /// <summary>The current or last stream, kept after it ended so the launcher can tell why.</summary>
    public StreamController? Current { get; private set; }

    /// <summary>A stream is connecting or playing and has not been asked to stop.</summary>
    public bool Active => Current is { State: StreamState.Connecting or StreamState.Streaming, IsStopping: false };

    public void Play(ConsoleEntry entry, StoredConsole console)
    {
        if (entry.Address is { } address)
            Connect((stream, restart) => stream.Start(_services.Tables, address, console, _services.Settings.Current, DualSense, restart));
    }

    public void PlayOverInternet(PsnConsole console) =>
        Connect((stream, restart) => stream.StartOverInternet(_services.Internet, console, _services.Settings.Current, DualSense, restart));

    public void Watch(IRelayedSession session, string consoleName)
    {
        _connect = null;
        Replace().Watch(session, consoleName, _services.Settings.Current);
    }

    /// <summary>Starts a new session to the console being played, with the saved settings.</summary>
    public void Restart()
    {
        if (_connect is { } connect)
            connect(Replace(), true);
    }

    public void Stop()
    {
        if (Active)
            _ = Current!.StopAsync();
    }

    /// <summary>Called every frame before drawing.</summary>
    public void Update()
    {
        _haptics.SetEnabled(Active && !Current!.Watching && _gamepad.IsUsbDualSense);
        if (Active)
            return;
        Current?.GamepadFeedback.Clear();
        _gamepad.ResetFeedback();
    }

    /// <summary>Draws the video and exchanges feedback and input with the console. Only while <see cref="Active"/>.</summary>
    public void Render((int Width, int Height) output, float refreshRate, ControllerState input)
    {
        var stream = Current!;
        var settings = _services.Settings.Current;
        stream.DecodePending();
        _presenter.SmoothMotion = settings.SmoothMotion;
        _presenter.Enhancement = Enhancement.From(settings);
        _presenter.RefreshRate = refreshRate;
        _presenter.Draw(output.Width, output.Height);
        while (stream.GamepadFeedback.TryDequeue(out var feedback))
            feedback(_gamepad);
        stream.UpdateInput(input);
    }

    public async ValueTask DisposeAsync()
    {
        _haptics.SetEnabled(false);
        _gamepad.ResetFeedback();
        Current?.GamepadFeedback.Clear();
        if (Current is not null)
            await Current.DisposeAsync();
    }

    // The console is told a DualSense is connected unless another kind of gamepad is in use.
    private bool DualSense => _gamepad.IsDualSense || !_gamepad.Connected;

    private void Connect(Action<StreamController, bool> connect)
    {
        _connect = connect;
        connect(Replace(), false);
    }

    /// <summary>Ends the previous stream and resets what it left behind before a new one starts.</summary>
    private StreamController Replace()
    {
        Current?.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _gamepad.ResetFeedback();
        _haptics.SetEnabled(false);
        _presenter.Clear();
        return Current = new StreamController(_presenter, _haptics, _services.Log.CreateLogger<StreamController>());
    }
}
