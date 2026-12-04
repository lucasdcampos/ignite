using System.Text.Json;
using Ignite.Core.Account;
using Ignite.Psn;
using Ignite.Psn.RemotePlay;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ignite.Core.Internet;

/// <summary>
/// Keeps the list of consoles PSN offers the signed-in account up to date, so they can be
/// played without pairing (docs/architecture.md#one-list-of-consoles).
/// </summary>
public sealed partial class OnlineConsoles
{
    public static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan RetryInterval = TimeSpan.FromMinutes(1);

    private readonly Func<CancellationToken, Task<IReadOnlyList<PsnConsole>>> _fetch;
    private readonly Func<string?> _signIn;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private volatile IReadOnlyList<PsnConsole> _consoles = [];
    private volatile Exception? _error;
    private volatile bool _busy;
    private volatile string? _listedFor;
    // UTC ticks; written by the fetch, read by the UI thread.
    private long _nextFetch;

    public OnlineConsoles(InternetConnector connector, AccountStore account, ILogger? logger = null)
        : this(connector.GetConsolesAsync, () => connector.Available ? account.AccountId?.ToBase64() : null, logger: logger)
    {
    }

    /// <param name="signIn">Identifies the sign-in that can list consoles, or null when there is none.</param>
    internal OnlineConsoles(Func<CancellationToken, Task<IReadOnlyList<PsnConsole>>> fetch, Func<string?> signIn, TimeProvider? time = null, ILogger? logger = null)
    {
        _logger = logger ?? NullLogger.Instance;
        _fetch = fetch;
        _signIn = signIn;
        _time = time ?? TimeProvider.System;
    }

    public IReadOnlyList<PsnConsole> Consoles => _consoles;

    /// <summary>Why the last attempt failed, or null.</summary>
    public Exception? Error => _error;

    /// <summary>True until the first list of the current sign-in arrived or failed.</summary>
    public bool Loading => _busy && _consoles.Count == 0 && _error is null;

    /// <summary>Starts a fetch when the list is stale or belongs to another sign-in. Cheap enough to call every frame.</summary>
    public void Update()
    {
        var signIn = _signIn();
        if (signIn != _listedFor)
        {
            _consoles = [];
            _error = null;
            _listedFor = signIn;
            Volatile.Write(ref _nextFetch, 0);
        }

        if (signIn is null || _busy || _time.GetUtcNow().UtcTicks < Volatile.Read(ref _nextFetch))
            return;
        _busy = true;
        _ = FetchAsync(signIn);
    }

    /// <summary>Fetches again on the next <see cref="Update"/>.</summary>
    public void Refresh() => Volatile.Write(ref _nextFetch, 0);

    private async Task FetchAsync(string signIn)
    {
        try
        {
            var consoles = await _fetch(CancellationToken.None);
            LogListed(_logger, new ConsoleNames(consoles));
            // A list for an earlier sign-in is dropped, and the new sign-in fetches at once.
            if (signIn == _listedFor)
            {
                _consoles = consoles;
                _error = null;
                Volatile.Write(ref _nextFetch, (_time.GetUtcNow() + RefreshInterval).UtcTicks);
            }
        }
        catch (Exception e) when (e is PsnException or HttpRequestException or OperationCanceledException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            LogFailed(_logger, e);
            if (signIn == _listedFor)
            {
                _error = e;
                Volatile.Write(ref _nextFetch, (_time.GetUtcNow() + RetryInterval).UtcTicks);
            }
        }
        finally
        {
            _busy = false;
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "PSN lists these consoles: {Consoles}")]
    private static partial void LogListed(ILogger logger, ConsoleNames consoles);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not list the consoles on PSN")]
    private static partial void LogFailed(ILogger logger, Exception error);

    /// <summary>Formats the list for the log only when the line is written.</summary>
    private readonly record struct ConsoleNames(IReadOnlyList<PsnConsole> Consoles)
    {
        public override string ToString() => Consoles.Count == 0
            ? "none"
            : string.Join(", ", Consoles.Select(c => c.RemotePlayEnabled ? c.Name : $"{c.Name} (Remote Play off)"));
    }
}
