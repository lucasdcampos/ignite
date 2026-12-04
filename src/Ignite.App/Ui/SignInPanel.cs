using Hexa.NET.ImGui;
using Ignite.App.Platform;
using Ignite.Protocol;
using Ignite.Psn;

namespace Ignite.App.Ui;

/// <summary>
/// PSN sign-in through the browser (docs/protocol/02-psn-account.md). The sign-in ends on a
/// redirect page the app cannot intercept, so the user copies its address and the panel
/// picks it up from the clipboard.
/// </summary>
internal sealed class SignInPanel
{
    private const int ClipboardPollMilliseconds = 500;

    private readonly AppServices _services;
    private readonly BackgroundJob _job = new();
    private bool _awaitingRedirect;
    private bool _showManualEntry;
    private long _lastClipboardCheck;
    private string? _ignoredClipboard;
    private string _redirectUrl = "";
    private string? _hint;

    public SignInPanel(AppServices services) => _services = services;

    /// <summary>The sign-in page was opened and the account is not signed in yet.</summary>
    public bool Waiting => _awaitingRedirect && _services.Account.AccountId is null;

    public void Cancel()
    {
        _awaitingRedirect = false;
        _showManualEntry = false;
        _job.ClearError();
        _hint = null;
    }

    /// <summary>How to finish the sign-in in the browser, and how it is going. Call every frame while <see cref="Waiting"/>.</summary>
    public void DrawWaiting()
    {
        Widgets.NumberedStep(1, "Sign in on the PlayStation page that opened in your browser.");
        Widgets.NumberedStep(2, "When the page goes blank or shows an error, copy its address with Ctrl+L, then Ctrl+C.");
        Widgets.Space(10);

        if (_job.Error is { } error)
            Widgets.Text($"{Icons.CircleAlert}  {error}", Theme.SmallSize, Theme.Danger);
        else if (_hint is not null)
            Widgets.Text($"{Icons.CircleAlert}  {_hint}", Theme.SmallSize, Theme.Warning);
        else
            Widgets.Progress(_job.Busy ? "Signing in..." : "Waiting for the address. Ignite picks it up by itself.", Theme.SmallSize);
        Widgets.Space(10);

        if (Widgets.Button($"{Icons.Clipboard}  Paste address", enabled: !_job.Busy, small: true))
            TrySignIn(SdlHost.ClipboardText() ?? "");
        ImGui.SameLine(0, Theme.Dp(8));
        if (Widgets.Button("Open the page again", ButtonKind.Ghost, small: true))
            Begin();
        ImGui.SameLine(0, Theme.Dp(8));
        if (Widgets.Button("Type it instead", ButtonKind.Ghost, small: true))
            _showManualEntry = !_showManualEntry;

        if (_showManualEntry)
        {
            Widgets.Space(4);
            ImGui.SetNextItemWidth(Widgets.Fill);
            if (ImGui.InputTextWithHint("##redirect", "https://remoteplay.dl.playstation.net/remoteplay/redirect?code=...", ref _redirectUrl, 2048, ImGuiInputTextFlags.EnterReturnsTrue))
                TrySignIn(_redirectUrl);
        }

        WatchClipboard();
    }

    /// <summary>Opens PlayStation's sign-in page in the browser and starts watching the clipboard.</summary>
    public void Begin()
    {
        _job.ClearError();
        _hint = null;
        try
        {
            SdlHost.OpenUrl(_services.CreatePsnAuth().LoginUri.ToString());
        }
        catch (PsnException e)
        {
            _hint = e.Message;
        }

        _awaitingRedirect = true;
        _ignoredClipboard = SdlHost.ClipboardText();
    }

    private void WatchClipboard()
    {
        var now = Environment.TickCount64;
        if (_job.Busy || now - _lastClipboardCheck < ClipboardPollMilliseconds)
            return;
        _lastClipboardCheck = now;

        var clipboard = SdlHost.ClipboardText();
        if (clipboard is null || clipboard == _ignoredClipboard
            || !clipboard.Contains("remoteplay/redirect", StringComparison.OrdinalIgnoreCase)
            || PsnAuthClient.ExtractCode(clipboard) is null)
        {
            return;
        }

        _ignoredClipboard = clipboard;
        TrySignIn(clipboard);
    }

    private void TrySignIn(string address)
    {
        var code = PsnAuthClient.ExtractCode(address);
        if (code is null)
        {
            _hint = "That isn't the sign-in address yet. Finish signing in, then copy the address of the page you end up on.";
            return;
        }

        _hint = null;
        _job.Run(async () =>
        {
            var client = _services.CreatePsnAuth();
            var tokens = await client.ExchangeCodeAsync(code);
            var userId = await client.GetUserIdAsync(tokens.AccessToken);
            _services.Account.Save(PsnAccountId.FromUserId(userId), refreshToken: tokens.RefreshToken);
            _redirectUrl = "";
            _awaitingRedirect = false;
            _showManualEntry = false;
        });
    }
}
