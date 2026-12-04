using System.Diagnostics;
using System.Net;
using Ignite.Protocol.Crypto;
using Ignite.Protocol.Punch;
using Ignite.Protocol.Registration;
using Ignite.Protocol.Rudp;
using Ignite.Protocol.Session;
using Ignite.Protocol.Stream;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ignite.Protocol;

/// <summary>
/// What an internet connection gets from its PSN session: the punched ctrl path, the keys
/// that replace registration, a way to punch the data path once the ctrl channel is up, and
/// the signaling itself, which the session disposes last (leaving the PSN session).
/// </summary>
public sealed record InternetPaths(
    PunchedPath Ctrl,
    PsnRegistrationKeys Keys,
    Func<CancellationToken, Task<PunchedPath>> PunchDataAsync,
    IAsyncDisposable? Signaling = null);

/// <summary>
/// Runs the complete connection sequence to a registered, awake console:
/// session request, ctrl channel, senkusha and stream connection (docs/protocol/README.md).
/// </summary>
public sealed partial class RemotePlaySession : IAsyncDisposable
{
    private static readonly TimeSpan SessionIdTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan SwitchTimeout = TimeSpan.FromSeconds(5);

    private readonly RpCipher _cipher;
    private readonly IAsyncDisposable? _signaling;

    private RemotePlaySession(CtrlChannel ctrl, StreamConnection stream, RpCipher cipher, NetworkProbe network, IAsyncDisposable? signaling = null)
    {
        Ctrl = ctrl;
        Stream = stream;
        _cipher = cipher;
        Network = network;
        _signaling = signaling;
    }

    public CtrlChannel Ctrl { get; }

    public StreamConnection Stream { get; }

    public NetworkProbe Network { get; }

    /// <summary>Completes with a reason when either channel ends.</summary>
    public async Task<string> WaitForEndAsync()
    {
        var ctrlClosed = Ctrl.Closed.ContinueWith(_ => "The console closed the control channel.", TaskScheduler.Default);
        return await await Task.WhenAny(Stream.Disconnected, ctrlClosed);
    }

    public static async Task<RemotePlaySession> ConnectAsync(
        RpCryptTables tables,
        IPAddress console,
        RegisteredConsole credentials,
        StreamOptions options,
        IStreamSink sink,
        LoginPasscodeProvider? passcodeProvider = null,
        ILogger? logger = null,
        CancellationToken cancellationToken = default)
    {
        var steps = new StepLog(logger);
        var nonce = await SessionRequest.RequestNonceAsync(new IPEndPoint(console, SessionRequest.DefaultPort), credentials.RegistKey, cancellationToken);
        steps.Done("Session request");
        var cipher = RpCipher.ForSession(tables, nonce, credentials.RpKey);
        var secrets = SessionSecrets.Generate();

        CtrlChannel? ctrl = null;
        try
        {
            ctrl = await CtrlChannel.ConnectAsync(new IPEndPoint(console, CtrlChannel.DefaultPort), credentials.RegistKey, cipher, secrets, options.Codec, cancellationToken);
            var sessionId = await ctrl.WaitForSessionIdAsync(passcodeProvider, SessionIdTimeout, cancellationToken);
            await ctrl.EnableFeaturesAsync(options.DualSense, cancellationToken);
            steps.Done("Ctrl channel");

            var network = await ProbeNetworkAsync(() => Senkusha.RunAsync(new IPEndPoint(console, Senkusha.DefaultPort), cancellationToken), NetworkProbe.LanDefault, steps);
            var stream = await StreamConnection.ConnectAsync(
                new IPEndPoint(console, StreamConnection.DefaultPort), options, cipher, secrets, sessionId, network, sink, cancellationToken);
            steps.Done("Stream connection");
            return new RemotePlaySession(ctrl, stream, cipher, network);
        }
        catch
        {
            if (ctrl is not null)
                await ctrl.DisposeAsync();
            cipher.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Runs the connection sequence of an internet connection over the punched paths
    /// (docs/protocol/17-rudp.md#order-of-the-internet-connection). The session takes the
    /// paths' sockets.
    /// </summary>
    public static async Task<RemotePlaySession> ConnectOverInternetAsync(
        RpCryptTables tables,
        PsnAccountId accountId,
        InternetPaths paths,
        StreamOptions options,
        IStreamSink sink,
        LoginPasscodeProvider? passcodeProvider = null,
        ILogger? logger = null,
        CancellationToken cancellationToken = default)
    {
        var steps = new StepLog(logger);
        var rudp = new RudpChannel(paths.Ctrl.Socket);
        CtrlChannel? ctrl = null;
        RpCipher? cipher = null;
        try
        {
            var credentials = await new RegistrationClient(tables).RegisterOverPsnAsync(rudp, accountId, paths.Keys, paths.Ctrl.LocalAddress, cancellationToken);
            steps.Done("Registration over PSN");
            var nonce = await SessionRequest.RequestNonceAsync(rudp, paths.Ctrl.Console, credentials.RegistKey, cancellationToken);
            steps.Done("Session request");
            cipher = RpCipher.ForSession(tables, nonce, credentials.RpKey);
            var secrets = SessionSecrets.Generate();

            ctrl = await CtrlChannel.ConnectOverRudpAsync(rudp, paths.Ctrl.Console, credentials.RegistKey, cipher, secrets, options.Codec, cancellationToken);
            var sessionId = await ctrl.WaitForSessionIdAsync(passcodeProvider, SessionIdTimeout, cancellationToken);
            await ctrl.EnableFeaturesAsync(options.DualSense, cancellationToken);
            steps.Done("Ctrl channel");

            var data = await paths.PunchDataAsync(cancellationToken);
            steps.Done("Data path");
            try
            {
                var network = await ProbeNetworkAsync(() => Senkusha.RunAsync(data.Socket, cancellationToken), NetworkProbe.InternetDefault, steps);
                await ctrl.SwitchToStreamConnectionAsync(SwitchTimeout, cancellationToken);
                var stream = await StreamConnection.ConnectAsync(data.Socket, options, cipher, secrets, sessionId, network, sink, cancellationToken);
                steps.Done("Stream connection");
                return new RemotePlaySession(ctrl, stream, cipher, network, paths.Signaling);
            }
            catch
            {
                data.Socket.Dispose();
                throw;
            }
        }
        catch
        {
            if (ctrl is not null)
                await ctrl.DisposeAsync();
            else
                await rudp.DisposeAsync();
            cipher?.Dispose();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await Stream.DisposeAsync();
        await Ctrl.DisposeAsync();
        _cipher.Dispose();
        if (_signaling is not null)
            await _signaling.DisposeAsync();
    }

    private static async Task<NetworkProbe> ProbeNetworkAsync(Func<Task<NetworkProbe>> probe, NetworkProbe fallback, StepLog steps)
    {
        try
        {
            var network = await probe();
            steps.Done($"Senkusha (MTU in {network.MtuIn}, out {network.MtuOut}, RTT {network.RttMilliseconds} ms)");
            return network;
        }
        catch (RemotePlayException e)
        {
            steps.Failed("Senkusha", e);
            return fallback;
        }
    }

    /// <summary>Logs how long each step of the connection sequence took.</summary>
    private sealed class StepLog(ILogger? logger)
    {
        private readonly ILogger _logger = logger ?? NullLogger.Instance;
        private readonly Stopwatch _clock = Stopwatch.StartNew();

        public void Done(string step) => LogStepDone(_logger, step, _clock.ElapsedMilliseconds);

        public void Failed(string step, Exception error) => LogStepFailed(_logger, step, _clock.ElapsedMilliseconds, error.Message);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "{Step} done after {Milliseconds} ms")]
    private static partial void LogStepDone(ILogger logger, string step, long milliseconds);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Step} failed after {Milliseconds} ms, using defaults: {Reason}")]
    private static partial void LogStepFailed(ILogger logger, string step, long milliseconds, string reason);
}
