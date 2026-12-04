using System.Diagnostics;
using Ignite.Core.Account;
using Ignite.Protocol;
using Ignite.Protocol.Crypto;
using Ignite.Protocol.Punch;
using Ignite.Protocol.Session;
using Ignite.Protocol.Stream;
using Ignite.Psn;
using Ignite.Psn.RemotePlay;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ignite.Core.Internet;

/// <summary>
/// Connects to a console over the internet: PSN introduces the two sides, both punch UDP
/// paths through their NATs, then the session runs over those paths (docs/architecture.md#internet-connection).
/// </summary>
public sealed partial class InternetConnector
{
    private readonly PsnAuthClient _auth;
    private readonly PsnRemotePlayApi _api;
    private readonly AccountStore _account;
    private readonly RpCryptTables _tables;
    private readonly Func<string, string, CancellationToken, Task<IPsnPushChannel>> _connectPush;
    private readonly PathPuncher _puncher;
    private readonly ILoggerFactory _log;
    private readonly ILogger _logger;

    public InternetConnector(HttpClient http, PsnOAuthOptions options, AccountStore account, RpCryptTables tables, ILoggerFactory? log = null)
        : this(new PsnAuthClient(http, options), new PsnRemotePlayApi(http), account, tables,
            async (fqdn, token, cancellationToken) => await PsnPushChannel.ConnectAsync(fqdn, token, cancellationToken),
            new PathPuncher((log ?? NullLoggerFactory.Instance).CreateLogger<PathPuncher>()),
            log)
    {
    }

    internal InternetConnector(
        PsnAuthClient auth,
        PsnRemotePlayApi api,
        AccountStore account,
        RpCryptTables tables,
        Func<string, string, CancellationToken, Task<IPsnPushChannel>> connectPush,
        PathPuncher puncher,
        ILoggerFactory? log = null)
    {
        _log = log ?? NullLoggerFactory.Instance;
        _logger = _log.CreateLogger<InternetConnector>();
        _auth = auth;
        _api = api;
        _account = account;
        _tables = tables;
        _connectPush = connectPush;
        _puncher = puncher;
    }

    /// <summary>Internet connections need a PSN sign-in that left a refresh token.</summary>
    public bool Available => _account.RefreshToken is not null;

    public async Task<IReadOnlyList<PsnConsole>> GetConsolesAsync(CancellationToken cancellationToken = default) =>
        await _api.GetConsolesAsync(await AccessTokenAsync(cancellationToken), cancellationToken);

    /// <param name="progress">Receives a short description of each step, for the user.</param>
    public async Task<RemotePlaySession> ConnectAsync(
        PsnConsole console,
        StreamOptions options,
        IStreamSink sink,
        LoginPasscodeProvider? passcodeProvider,
        Action<string> progress,
        CancellationToken cancellationToken = default)
    {
        var clock = Stopwatch.StartNew();
        void Step(string message)
        {
            LogStep(_logger, message, clock.ElapsedMilliseconds);
            progress(message);
        }

        LogConnecting(_logger, console.Name);
        Step("Signing in to PSN...");
        var token = await AccessTokenAsync(cancellationToken);
        var push = await _connectPush(await _api.GetPushServerAsync(token, cancellationToken), token, cancellationToken);
        var psn = await PsnRemotePlaySession.OpenAsync(_api, push, token, _log.CreateLogger<PsnRemotePlaySession>(), cancellationToken);
        var signaling = new InternetSignaling(psn, _log.CreateLogger<PunchSession>());
        try
        {
            Step($"Asking {console.Name} to join...");
            var keys = await psn.StartAsync(console.Duid, cancellationToken);

            Step($"Opening a path to {console.Name}...");
            var ctrl = await _puncher.PunchAsync(signaling.Punch, cancellationToken);

            Step($"Connecting to {console.Name}...");
            var paths = new InternetPaths(
                ctrl,
                new PsnRegistrationKeys(keys.Data1, keys.Data2, keys.CustomData1),
                token => _puncher.PunchAsync(signaling.Punch, token),
                signaling);
            return await RemotePlaySession.ConnectOverInternetAsync(_tables, PsnAccountId.FromUserId(psn.AccountId), paths, options, sink, passcodeProvider, _log.CreateLogger<RemotePlaySession>(), cancellationToken);
        }
        catch
        {
            await signaling.DisposeAsync();
            throw;
        }
    }

    private async Task<string> AccessTokenAsync(CancellationToken cancellationToken)
    {
        var refreshToken = _account.RefreshToken
            ?? throw new PsnException("Sign in with PSN to play over the internet.");
        var tokens = await _auth.RefreshAsync(refreshToken, cancellationToken);
        if (tokens.RefreshToken is { } next && next != refreshToken)
            _account.ReplaceRefreshToken(next);
        return tokens.AccessToken;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Connecting to {Console} over the internet")]
    private static partial void LogConnecting(ILogger logger, string console);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Step} ({Milliseconds} ms)")]
    private static partial void LogStep(ILogger logger, string step, long milliseconds);

    /// <summary>The PSN session and its punch messages, kept until the stream ends.</summary>
    private sealed class InternetSignaling : IPunchSignaling, IAsyncDisposable
    {
        private readonly PsnRemotePlaySession _psn;

        public InternetSignaling(PsnRemotePlaySession psn, ILogger logger)
        {
            _psn = psn;
            Punch = new PunchSession(this, psn.AccountId, logger);
        }

        public PunchSession Punch { get; }

        public Task SendAsync(string body, CancellationToken cancellationToken) => _psn.SendMessageAsync(body, cancellationToken);

        public Task<string> ReceiveAsync(CancellationToken cancellationToken) => _psn.ReceiveMessageAsync(cancellationToken);

        public async ValueTask DisposeAsync()
        {
            await Punch.DisposeAsync();
            await _psn.DisposeAsync();
        }
    }
}
