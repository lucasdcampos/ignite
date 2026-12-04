using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ignite.Protocol.Punch;

/// <summary>Carries punch message bodies between the client and the console (PSN session messages).</summary>
public interface IPunchSignaling
{
    Task SendAsync(string body, CancellationToken cancellationToken);

    /// <summary>Returns the next body from the console; throws when the session has ended.</summary>
    Task<string> ReceiveAsync(CancellationToken cancellationToken);
}

/// <summary>
/// The client's side of the punch messages of one PSN session: its identifiers, request ids,
/// and the console's messages. Every console OFFER is acknowledged as soon as it arrives
/// (docs/protocol/16-hole-punching.md#session-message-body); a repeated OFFER is acknowledged
/// again but not handed out twice.
/// </summary>
public sealed partial class PunchSession : IAsyncDisposable
{
    public const int HashedIdSize = 20;

    private readonly IPunchSignaling _signaling;
    private readonly long _accountId;
    private readonly List<PunchMessage> _backlog = [];
    private readonly HashSet<int> _offers = [];
    private readonly Lock _lock = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _pump;
    private readonly ILogger _logger;
    private TaskCompletionSource _arrived = NewSignal();
    private Exception? _ended;
    private int _nextRequestId = 1;

    public PunchSession(IPunchSignaling signaling, long accountId, ILogger? logger = null)
        : this(signaling, accountId, (ushort)RandomNumberGenerator.GetInt32(1, ushort.MaxValue + 1), RandomNumberGenerator.GetBytes(HashedIdSize), logger)
    {
    }

    internal PunchSession(IPunchSignaling signaling, long accountId, ushort clientSid, byte[] clientHashedId, ILogger? logger = null)
    {
        _signaling = signaling;
        _logger = logger ?? NullLogger.Instance;
        _accountId = accountId;
        ClientSid = clientSid;
        ClientHashedId = clientHashedId;
        _pump = Task.Run(() => PumpAsync(_stop.Token));
    }

    public ushort ClientSid { get; }

    public byte[] ClientHashedId { get; }

    internal int NextRequestId() => Interlocked.Increment(ref _nextRequestId) - 1;

    internal Task SendAsync(PunchMessage message, CancellationToken cancellationToken)
    {
        LogSent(_logger, message.Action, message.RequestId);
        return _signaling.SendAsync(message.Serialize(_accountId), cancellationToken);
    }

    /// <summary>Waits for a console message; messages that do not match stay for later waits.</summary>
    internal async Task<PunchMessage> WaitForAsync(Func<PunchMessage, bool> match, TimeSpan timeout, string what, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        while (true)
        {
            Task arrived;
            lock (_lock)
            {
                var index = _backlog.FindIndex(m => match(m));
                if (index >= 0)
                {
                    var message = _backlog[index];
                    _backlog.RemoveAt(index);
                    return message;
                }

                if (_ended is not null)
                    throw new RemotePlayException(RemotePlayError.Disconnected, $"The console ended the PSN session while the client waited for {what}.", _ended);
                arrived = _arrived.Task;
            }

            try
            {
                await arrived.WaitAsync(deadline.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new RemotePlayException(RemotePlayError.ConsoleNotFound, $"The console did not send {what} through PSN.");
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        try
        {
            await _pump;
        }
        catch (OperationCanceledException)
        {
        }

        _stop.Dispose();
    }

    private async Task PumpAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                var message = PunchMessage.Parse(await _signaling.ReceiveAsync(cancellationToken));
                if (message is null)
                    continue;
                LogReceived(_logger, message.Action, message.RequestId);
                if (message.Action == PunchAction.Offer)
                {
                    await SendAsync(PunchMessage.Acknowledge(message.RequestId), cancellationToken);

                    // The console resends an OFFER it has not seen acknowledged yet; taking a
                    // resent ctrl OFFER for the data path would check the wrong port.
                    if (!_offers.Add(message.RequestId))
                        continue;
                }

                if (message.Action == PunchAction.Terminate)
                    throw new RemotePlayException(RemotePlayError.Disconnected, "The console terminated the connection.");
                Publish(message, null);
            }
        }
        catch (Exception e) when (!cancellationToken.IsCancellationRequested)
        {
            Publish(null, e);
        }
    }

    private void Publish(PunchMessage? message, Exception? ended)
    {
        TaskCompletionSource arrived;
        lock (_lock)
        {
            if (message is not null)
                _backlog.Add(message);
            _ended ??= ended;
            arrived = _arrived;
            _arrived = NewSignal();
        }

        arrived.TrySetResult();
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Sent {Action} {RequestId}")]
    private static partial void LogSent(ILogger logger, PunchAction action, int requestId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Received {Action} {RequestId}")]
    private static partial void LogReceived(ILogger logger, PunchAction action, int requestId);

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
