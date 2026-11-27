using System.Net;
using Ignite.Protocol.Crypto;
using Ignite.Protocol.Punch;
using Ignite.Protocol.Registration;
using Ignite.Protocol.Rudp;
using Ignite.Protocol.Session;
using Ignite.Protocol.Stream;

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
public sealed class RemotePlaySession : IAsyncDisposable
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
        CancellationToken cancellationToken = default)
    {
        var nonce = await SessionRequest.RequestNonceAsync(new IPEndPoint(console, SessionRequest.DefaultPort), credentials.RegistKey, cancellationToken);
        var cipher = RpCipher.ForSession(tables, nonce, credentials.RpKey);
        var secrets = SessionSecrets.Generate();

        CtrlChannel? ctrl = null;
        try
        {
            ctrl = await CtrlChannel.ConnectAsync(new IPEndPoint(console, CtrlChannel.DefaultPort), credentials.RegistKey, cipher, secrets, options.Codec, cancellationToken);
            var sessionId = await ctrl.WaitForSessionIdAsync(passcodeProvider, SessionIdTimeout, cancellationToken);
            await ctrl.EnableFeaturesAsync(options.DualSense, cancellationToken);

            var network = await ProbeNetworkAsync(() => Senkusha.RunAsync(new IPEndPoint(console, Senkusha.DefaultPort), cancellationToken));
            var stream = await StreamConnection.ConnectAsync(
                new IPEndPoint(console, StreamConnection.DefaultPort), options, cipher, secrets, sessionId, network, sink, cancellationToken);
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
        CancellationToken cancellationToken = default)
    {
        var rudp = new RudpChannel(paths.Ctrl.Socket);
        CtrlChannel? ctrl = null;
        RpCipher? cipher = null;
        try
        {
            var credentials = await new RegistrationClient(tables).RegisterOverPsnAsync(rudp, accountId, paths.Keys, paths.Ctrl.LocalAddress, cancellationToken);
            var nonce = await SessionRequest.RequestNonceAsync(rudp, paths.Ctrl.Console, credentials.RegistKey, cancellationToken);
            cipher = RpCipher.ForSession(tables, nonce, credentials.RpKey);
            var secrets = SessionSecrets.Generate();

            ctrl = await CtrlChannel.ConnectOverRudpAsync(rudp, paths.Ctrl.Console, credentials.RegistKey, cipher, secrets, options.Codec, cancellationToken);
            var sessionId = await ctrl.WaitForSessionIdAsync(passcodeProvider, SessionIdTimeout, cancellationToken);
            await ctrl.EnableFeaturesAsync(options.DualSense, cancellationToken);

            var data = await paths.PunchDataAsync(cancellationToken);
            try
            {
                var network = await ProbeNetworkAsync(() => Senkusha.RunAsync(data.Socket, cancellationToken));
                await ctrl.SwitchToStreamConnectionAsync(SwitchTimeout, cancellationToken);
                var stream = await StreamConnection.ConnectAsync(data.Socket, options, cipher, secrets, sessionId, network, sink, cancellationToken);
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

    private static async Task<NetworkProbe> ProbeNetworkAsync(Func<Task<NetworkProbe>> probe)
    {
        try
        {
            return await probe();
        }
        catch (RemotePlayException)
        {
            return NetworkProbe.LanDefault;
        }
    }
}
