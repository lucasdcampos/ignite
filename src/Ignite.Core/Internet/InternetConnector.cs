using Ignite.Core.Account;
using Ignite.Protocol;
using Ignite.Protocol.Crypto;
using Ignite.Protocol.Punch;
using Ignite.Protocol.Session;
using Ignite.Protocol.Stream;
using Ignite.Psn;
using Ignite.Psn.RemotePlay;

namespace Ignite.Core.Internet;

/// <summary>
/// Connects to a console over the internet: PSN introduces the two sides, both punch UDP
/// paths through their NATs, then the session runs over those paths (docs/architecture.md#internet-connection).
/// </summary>
public sealed class InternetConnector
{
    private readonly PsnAuthClient _auth;
    private readonly PsnRemotePlayApi _api;
    private readonly AccountStore _account;
    private readonly RpCryptTables _tables;
    private readonly Func<string, string, CancellationToken, Task<IPsnPushChannel>> _connectPush;
    private readonly PathPuncher _puncher;

    public InternetConnector(HttpClient http, PsnOAuthOptions options, AccountStore account, RpCryptTables tables)
        : this(new PsnAuthClient(http, options), new PsnRemotePlayApi(http), account, tables,
            async (fqdn, token, cancellationToken) => await PsnPushChannel.ConnectAsync(fqdn, token, cancellationToken),
            new PathPuncher())
    {
    }

    internal InternetConnector(
        PsnAuthClient auth,
        PsnRemotePlayApi api,
        AccountStore account,
        RpCryptTables tables,
        Func<string, string, CancellationToken, Task<IPsnPushChannel>> connectPush,
        PathPuncher puncher)
    {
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
        progress("Signing in to PSN...");
        var token = await AccessTokenAsync(cancellationToken);
        var push = await _connectPush(await _api.GetPushServerAsync(token, cancellationToken), token, cancellationToken);
        var psn = await PsnRemotePlaySession.OpenAsync(_api, push, token, cancellationToken);
        var signaling = new InternetSignaling(psn);
        try
        {
            progress($"Asking {console.Name} to join...");
            var keys = await psn.StartAsync(console.Duid, cancellationToken);

            progress($"Opening a path to {console.Name}...");
            var ctrl = await _puncher.PunchAsync(signaling.Punch, cancellationToken);

            progress($"Connecting to {console.Name}...");
            var paths = new InternetPaths(
                ctrl,
                new PsnRegistrationKeys(keys.Data1, keys.Data2, keys.CustomData1),
                token => _puncher.PunchAsync(signaling.Punch, token),
                signaling);
            return await RemotePlaySession.ConnectOverInternetAsync(_tables, PsnAccountId.FromUserId(psn.AccountId), paths, options, sink, passcodeProvider, cancellationToken);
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

    /// <summary>The PSN session and its punch messages, kept until the stream ends.</summary>
    private sealed class InternetSignaling : IPunchSignaling, IAsyncDisposable
    {
        private readonly PsnRemotePlaySession _psn;

        public InternetSignaling(PsnRemotePlaySession psn)
        {
            _psn = psn;
            Punch = new PunchSession(this, psn.AccountId);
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
