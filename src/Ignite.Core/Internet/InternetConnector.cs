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
    private readonly TimeProvider _time;
    private readonly Lock _tokenLock = new();
    private Task<PsnTokens>? _tokens;
    private string? _tokensFrom;

    public InternetConnector(HttpClient http, PsnOAuthOptions options, AccountStore account, RpCryptTables tables, ILoggerFactory? log = null, TimeProvider? time = null)
        : this(new PsnAuthClient(http, options, time), new PsnRemotePlayApi(http), account, tables,
            async (fqdn, token, cancellationToken) => await PsnPushChannel.ConnectAsync(fqdn, token, cancellationToken),
            new PathPuncher((log ?? NullLoggerFactory.Instance).CreateLogger<PathPuncher>()),
            log,
            time)
    {
    }

    internal InternetConnector(
        PsnAuthClient auth,
        PsnRemotePlayApi api,
        AccountStore account,
        RpCryptTables tables,
        Func<string, string, CancellationToken, Task<IPsnPushChannel>> connectPush,
        PathPuncher puncher,
        ILoggerFactory? log = null,
        TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
        _log = log ?? NullLoggerFactory.Instance;
        _logger = _log.CreateLogger<InternetConnector>();
        _auth = auth;
        _api = api;
        _account = account;
        _tables = tables;
        _connectPush = connectPush;
        _puncher = puncher;
    }

    /// <summary>How long an access token must still be valid to be reused.</summary>
    internal static readonly TimeSpan TokenMargin = TimeSpan.FromMinutes(5);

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
        var psn = await PsnRemotePlaySession.OpenAsync(_api, push, AccessTokenAsync, _log.CreateLogger<PsnRemotePlaySession>(), cancellationToken);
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

    /// <summary>
    /// An access token valid for at least <see cref="TokenMargin"/>. Tokens are reused until then,
    /// and one refresh at a time runs: PSN may rotate the refresh token, and a second refresh
    /// with the old one would fail.
    /// </summary>
    private async Task<string> AccessTokenAsync(CancellationToken cancellationToken)
    {
        var refreshToken = _account.RefreshToken
            ?? throw new PsnException("Sign in with PSN to play over the internet.", needsSignIn: true);
        Task<PsnTokens> tokens;
        lock (_tokenLock)
        {
            if (_tokens is null || _tokensFrom != refreshToken || !IsFresh(_tokens))
            {
                _tokens = RefreshAsync(refreshToken);
                _tokensFrom = refreshToken;
            }

            tokens = _tokens;
        }

        return (await tokens.WaitAsync(cancellationToken)).AccessToken;
    }

    private bool IsFresh(Task<PsnTokens> tokens) =>
        !tokens.IsCompleted || (tokens.IsCompletedSuccessfully && tokens.Result.ExpiresAt - TokenMargin > _time.GetUtcNow());

    // Not cancelled with the caller: another caller may be waiting for the same refresh.
    private async Task<PsnTokens> RefreshAsync(string refreshToken)
    {
        var tokens = await _auth.RefreshAsync(refreshToken, CancellationToken.None);
        if (tokens.RefreshToken is { } next && next != refreshToken)
        {
            _account.ReplaceRefreshToken(next);
            lock (_tokenLock)
                _tokensFrom = next;
        }

        return tokens;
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
