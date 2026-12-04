using System.Security.Cryptography;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ignite.Psn.RemotePlay;

/// <summary>Returns a PSN access token that is valid now; a session may outlive the token it started with.</summary>
public delegate Task<string> PsnAccessToken(CancellationToken cancellationToken);

/// <summary>The keys a PSN session hands out for registration over PSN.</summary>
public sealed record PsnSessionKeys(byte[] Data1, byte[] Data2, byte[] CustomData1);

/// <summary>
/// One Remote Play session on PSN: it introduces the client to a console and carries the
/// session messages of hole punching (docs/protocol/15-psn-session.md).
/// </summary>
public sealed partial class PsnRemotePlaySession : IAsyncDisposable
{
    private const int KeySize = 16;
    private const int MaxCustomData1Extra = 4;
    private const string PayloadBodyMarker = "body=";
    private static readonly TimeSpan JoinTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan LeaveTimeout = TimeSpan.FromSeconds(3);

    private readonly PsnRemotePlayApi _api;
    private readonly IPsnPushChannel _push;
    private readonly PsnAccessToken _accessToken;
    private readonly Channel<PsnNotification> _notifications = Channel.CreateUnbounded<PsnNotification>();
    private readonly Channel<string> _messages = Channel.CreateUnbounded<string>();
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _pump;
    private readonly ILogger _logger;
    private string? _consoleDuid;

    private PsnRemotePlaySession(PsnRemotePlayApi api, IPsnPushChannel push, PsnAccessToken accessToken, ILogger? logger)
    {
        _api = api;
        _push = push;
        _accessToken = accessToken;
        _logger = logger ?? NullLogger.Instance;
        _pump = Task.Run(() => PumpAsync(_stop.Token));
    }

    public string SessionId { get; private set; } = "";

    public long AccountId { get; private set; }

    /// <summary>Creates a session bound to <paramref name="push"/>, which the session then owns.</summary>
    public static async Task<PsnRemotePlaySession> OpenAsync(PsnRemotePlayApi api, IPsnPushChannel push, PsnAccessToken accessToken, ILogger? logger = null, CancellationToken cancellationToken = default)
    {
        var session = new PsnRemotePlaySession(api, push, accessToken, logger);
        try
        {
            (session.SessionId, session.AccountId) = await api.CreateSessionAsync(await accessToken(cancellationToken), Guid.NewGuid().ToString(), cancellationToken);
            await session.WaitForAllAsync([PsnNotification.SessionCreated, PsnNotification.MemberCreated], _ => true, "the session to be created", cancellationToken);
            return session;
        }
        catch
        {
            await session.DisposeAsync();
            throw;
        }
    }

    /// <summary>Asks the console to join and returns the keys for registration over PSN.</summary>
    public async Task<PsnSessionKeys> StartAsync(string consoleDuid, CancellationToken cancellationToken = default)
    {
        _consoleDuid = consoleDuid;
        var data1 = RandomNumberGenerator.GetBytes(KeySize);
        var data2 = RandomNumberGenerator.GetBytes(KeySize);
        await _api.StartRemotePlayAsync(await _accessToken(cancellationToken), consoleDuid, AccountId, SessionId, data1, data2, cancellationToken);

        byte[]? customData1 = null;
        await WaitForAllAsync(
            [PsnNotification.MemberCreated, PsnNotification.CustomData1Updated],
            notification => notification.DataType switch
            {
                PsnNotification.MemberCreated => string.Equals(notification.StringAt("/body/data/members/0/deviceUniqueId"), consoleDuid, StringComparison.OrdinalIgnoreCase),
                _ => (customData1 = DecodeCustomData1(notification.StringAt("/body/data/customData1"))) is not null,
            },
            "the console to join (is it on or in rest mode, with Remote Play enabled for this account?)",
            cancellationToken);
        return new PsnSessionKeys(data1, data2, customData1!);
    }

    public async Task SendMessageAsync(string body, CancellationToken cancellationToken = default)
    {
        var consoleDuid = _consoleDuid ?? throw new InvalidOperationException("The session has not been started.");
        await _api.SendSessionMessageAsync(await _accessToken(cancellationToken), SessionId, AccountId, consoleDuid, body, cancellationToken);
    }

    /// <summary>Returns the body of the next session message from the console.</summary>
    public async Task<string> ReceiveMessageAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            return await _messages.Reader.ReadAsync(cancellationToken);
        }
        catch (ChannelClosedException e)
        {
            throw new PsnException("The PSN push notification channel closed.", e);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (SessionId.Length > 0)
        {
            try
            {
                using var timeout = new CancellationTokenSource(LeaveTimeout);
                await _api.LeaveSessionAsync(await _accessToken(timeout.Token), SessionId, timeout.Token);
                await WaitForAnyAsync([PsnNotification.MemberDeleted, PsnNotification.SessionDeleted], timeout.Token);
            }
            catch (Exception e) when (e is PsnException or HttpRequestException or OperationCanceledException or ChannelClosedException)
            {
            }
        }

        await _stop.CancelAsync();
        await _push.DisposeAsync();
        try
        {
            await _pump;
        }
        catch (OperationCanceledException)
        {
        }

        _stop.Dispose();
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "PSN notification {DataType}")]
    private static partial void LogNotification(ILogger logger, string dataType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The PSN push notification channel failed")]
    private static partial void LogPushFailed(ILogger logger, Exception error);

    internal static byte[]? DecodeCustomData1(string? value)
    {
        try
        {
            if (value is null)
                return null;
            var once = Convert.FromBase64String(value);
            var twice = Convert.FromBase64String(System.Text.Encoding.ASCII.GetString(once));
            return twice.Length is >= KeySize and <= KeySize + MaxCustomData1Extra ? twice[..KeySize] : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    internal static string? MessageBody(PsnNotification notification)
    {
        var payload = notification.StringAt("/body/data/sessionMessage/payload");
        var marker = payload?.IndexOf(PayloadBodyMarker, StringComparison.Ordinal) ?? -1;
        return marker < 0 ? null : payload![(marker + PayloadBodyMarker.Length)..];
    }

    private async Task WaitForAllAsync(string[] types, Func<PsnNotification, bool> accept, string what, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(JoinTimeout);
        var missing = new HashSet<string>(types);
        try
        {
            while (missing.Count > 0)
            {
                var notification = await _notifications.Reader.ReadAsync(timeout.Token);
                if (missing.Contains(notification.DataType) && accept(notification))
                    missing.Remove(notification.DataType);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new PsnException($"PSN timed out waiting for {what}.");
        }
        catch (ChannelClosedException e)
        {
            throw new PsnException($"The PSN push notification channel closed while waiting for {what}.", e);
        }
    }

    private async Task WaitForAnyAsync(string[] types, CancellationToken cancellationToken)
    {
        while (Array.IndexOf(types, (await _notifications.Reader.ReadAsync(cancellationToken)).DataType) < 0)
        {
        }
    }

    private async Task PumpAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                var notification = await _push.ReceiveAsync(cancellationToken);
                LogNotification(_logger, notification.DataType);
                if (notification.DataType == PsnNotification.SessionMessageCreated)
                {
                    if (MessageBody(notification) is { } body)
                        await _messages.Writer.WriteAsync(body, cancellationToken);
                }
                else
                {
                    await _notifications.Writer.WriteAsync(notification, cancellationToken);
                }
            }
        }
        catch (Exception e) when (!cancellationToken.IsCancellationRequested)
        {
            LogPushFailed(_logger, e);
            _notifications.Writer.TryComplete(e);
            _messages.Writer.TryComplete(e);
        }
        finally
        {
            _notifications.Writer.TryComplete();
            _messages.Writer.TryComplete();
        }
    }
}
