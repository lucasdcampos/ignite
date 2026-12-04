using Ignite.Core.Account;
using Ignite.Core.Consoles;
using Ignite.Core.Diagnostics;
using Ignite.Core.Internet;
using Ignite.Core.Settings;
using Ignite.Core.Storage;
using Ignite.Core.Updates;
using Ignite.Media;
using Ignite.Protocol.Crypto;
using Ignite.Psn;
using Microsoft.Extensions.Logging;

namespace Ignite.App;

/// <summary>Application-wide services built at start-up.</summary>
internal sealed class AppServices : IAsyncDisposable
{
    private readonly HttpClient _http = new();

    public AppServices(AppPaths paths, IUpdateFeed updates)
    {
        Paths = paths;
        Log = new FileLog(paths.LogFile);
        Updater = new AppUpdater(updates);
        Settings = new SettingsStore(Paths);
        Consoles = new ConsoleRegistry(Paths);
        Account = new AccountStore(Paths);
        Browser = new ConsoleBrowser(Consoles);
        Internet = new InternetConnector(_http, PsnOptions, Account, Tables, Log);

        try
        {
            FfmpegVersion = FfmpegLibrary.Load(Settings.Current.FfmpegPath);
        }
        catch (Exception e) when (e is DllNotFoundException or NotSupportedException or EntryPointNotFoundException or InvalidOperationException)
        {
            Log.CreateLogger<AppServices>().FfmpegFailed(e);
            StartupProblems.Add($"FFmpeg could not be loaded: {e.Message} Reinstall Ignite or set the FFmpeg folder in Settings > Advanced.");
        }
    }

    public AppPaths Paths { get; }

    public FileLog Log { get; }

    public SettingsStore Settings { get; }

    public ConsoleRegistry Consoles { get; }

    public AccountStore Account { get; }

    public ConsoleBrowser Browser { get; }

    public InternetConnector Internet { get; }

    public ConsoleSharing Sharing { get; } = new();

    public AppUpdater Updater { get; }

    public RpCryptTables Tables { get; } = RpCryptTables.Default;

    public string? FfmpegVersion { get; }

    public List<string> StartupProblems { get; } = [];

    public PsnOAuthOptions PsnOptions => PsnOAuthOptions.Resolve(Settings.Current.PsnClientId, Settings.Current.PsnClientSecret);

    /// <summary>
    /// True until the first-run setup is finished. Installations that already have an account
    /// and a paired console (from before the setup existed) do not need it.
    /// </summary>
    public bool NeedsSetup => !Settings.Current.SetupCompleted && (Account.AccountId is null || Consoles.Consoles.Count == 0);

    public async ValueTask DisposeAsync()
    {
        Sharing.Dispose();
        Updater.Dispose();
        _http.Dispose();
        await Browser.DisposeAsync();
        Log.Dispose();
    }
}
