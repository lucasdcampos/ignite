using System.Net;
using System.Numerics;
using Hexa.NET.ImGui;
using Ignite.Core.Consoles;
using Ignite.App.Streaming;
using Ignite.Core.Updates;
using Ignite.Psn;
using Ignite.Protocol.Discovery;
using Ignite.Psn.RemotePlay;
using Ignite.Relay;

namespace Ignite.App.Ui;

/// <summary>
/// The launcher: one card per console, paired on this network or listed by PSN, with a single
/// main action (docs/architecture.md#one-list-of-consoles).
/// </summary>
internal sealed class HomeScreen
{
    private const float CardWidth = 300;
    private const float CardHeight = 240;
    private const float ActionHeight = 52;

    private readonly AppServices _services;
    private readonly ForgetConsoleDialog _forget;
    private readonly WakeAndPlay _wake = new();
    private readonly BackgroundJob _wakeJob = new();
    private IReadOnlyList<ConsoleEntry> _entries = [];
    private string? _notice;
    private Exception? _dismissedOnlineError;

    public HomeScreen(AppServices services, ForgetConsoleDialog forget)
    {
        _services = services;
        _forget = forget;
    }

    public event Action<ConsoleEntry, StoredConsole>? PlayRequested;

    public event Action? PairRequested;

    /// <summary>The user wants to watch a friend's stream of the shared console.</summary>
    public event Action<IRelayedSession, string>? WatchRequested;

    /// <summary>The user wants to play a console through PSN.</summary>
    public event Action<PsnConsole>? InternetPlayRequested;

    /// <summary>The stored sign-in cannot list consoles; the user should sign in again.</summary>
    public event Action? SignInRequested;

    public void ShowNotice(string message) => _notice = message;

    /// <summary>
    /// Work that must go on whichever launcher page is open: discovery results, the PSN list,
    /// turning a console on and following the shared console.
    /// </summary>
    public void Update()
    {
        _entries = _services.Browser.Snapshot();
        _services.Online.Update();
        UpdateWake(_entries);
        _services.Sharing.Follow(_entries);
    }

    public void Draw(bool showWelcome = true)
    {
        var consoles = PlayableConsoles.Merge(_entries, _services.Online.Consoles);
        Widgets.BeginColumn("home");
        if (showWelcome)
            DrawWelcome();
        else
            Widgets.Space(32);
        DrawHeader(consoles.Count > 0);
        Widgets.Space(4);
        DrawNotices(_entries, consoles);

        if (consoles.Count == 0)
            DrawEmptyState();
        else
            DrawGrid(consoles);

        _forget.Draw();
        Widgets.Space(32);
        Widgets.EndColumn();
    }

    private void DrawWelcome()
    {
        var start = ImGui.GetCursorScreenPos();
        var width = ImGui.GetContentRegionAvail().X;
        var windowHeight = ImGui.GetMainViewport().WorkSize.Y / Theme.Dp(1);
        var height = Theme.Dp(Math.Clamp(windowHeight * 0.42f, 260, 376));
        var draw = ImGui.GetWindowDrawList();
        var right = start.X + width;
        var bottom = start.Y + height;
        draw.PushClipRect(start, new Vector2(right, bottom), true);

        LauncherGraphics.Horizon(draw, start, new Vector2(width, height));

        var showArt = width >= Theme.Dp(760);
        if (showArt)
        {
            ConsoleArt.Draw(draw, new Vector2(right - height * 0.95f, start.Y + height * 0.06f), height * 1.3f,
                blue: true, fadeStart: 0.44f, fadeEnd: 0.72f);
        }

        draw.PopClipRect();
        var cursor = ImGui.GetCursorPos();
        ImGui.SetCursorPos(cursor + new Vector2(0, height * 0.36f));
        var signedIn = _services.Account.AccountId is not null;
        var greeting = signedIn
            ? _services.Account.OnlineName is { Length: > 0 } name ? $"Welcome back, {name}" : "Welcome back"
            : "Welcome to Ignite";
        var fontSize = showArt ? 46 : 38;
        var textWidth = width - (showArt ? height * 0.9f + Theme.Dp(24) : 0);
        var fullGreeting = greeting;
        ImGui.PushFont(Theme.SemiBold, fontSize);
        greeting = Widgets.Ellipsize(greeting, textWidth);
        ImGui.PopFont();
        Widgets.Text(greeting, fontSize, bold: true, wrap: false);
        if (greeting != fullGreeting)
            ImGui.SetItemTooltip(fullGreeting);
        ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + textWidth);
        Widgets.Text("Connect to your PlayStation 5 and play remotely.", 20, Theme.TextMuted);
        ImGui.PopTextWrapPos();
        ImGui.SetCursorPos(cursor + new Vector2(0, height));
        ImGui.Dummy(Vector2.Zero);
    }

    /// <summary>The title, with a button to pair another console once there is one.</summary>
    private void DrawHeader(bool anyConsole)
    {
        var start = ImGui.GetCursorPos();
        var width = ImGui.GetContentRegionAvail().X;
        ImGui.SetCursorPos(start + Theme.Dp(0, (ActionHeight - 28) / 2));
        Widgets.Text("Consoles", 28, bold: true);
        if (anyConsole)
        {
            var label = $"{Icons.Plus}  Pair a console";
            ImGui.SetCursorPos(start + new Vector2(width - Widgets.ButtonWidth(label, textSize: 18), 0));
            if (Widgets.Button(label, height: Theme.Dp(ActionHeight), textSize: 18))
                PairRequested?.Invoke();
        }
        ImGui.SetCursorPos(start + Theme.Dp(0, ActionHeight));
        ImGui.Dummy(Vector2.Zero);
    }

    private void DrawNotices(IReadOnlyList<ConsoleEntry> entries, IReadOnlyList<PlayableConsole> consoles)
    {
        foreach (var problem in _services.StartupProblems)
            Widgets.Notice(problem, Icons.CircleAlert, problem, Theme.Danger);
        if (_notice is not null && Widgets.Notice("notice", Icons.Info, _notice, Theme.TextMuted, closable: true))
            _notice = null;
        if (_wakeJob.Error is { } error && Widgets.Notice("wake-error", Icons.CircleAlert, $"Could not wake the console: {error}", Theme.Danger, closable: true))
            _wakeJob.ClearError();
        DrawSharingNotices(entries);
        DrawUpdateNotice();
        DrawOnlineNotices();

        // A console PSN lists already has a card that plays it without pairing.
        var found = entries.FirstOrDefault(e => !e.Registered && e.State == ConsoleState.Ready && !consoles.Any(c => ReferenceEquals(c.Local, e)));
        if (found is not null && Widgets.Notice("found", Icons.Gamepad, $"{found.Name} is on your network. Pair it to play it here.", Theme.Text, "Pair"))
            PairRequested?.Invoke();
    }

    private void DrawOnlineNotices()
    {
        var online = _services.Online;
        if (_services.Account.AccountId is not null && !_services.Internet.Available)
        {
            if (Widgets.Notice("sign-in-again", Icons.User, "Sign in to PlayStation Network again to play without pairing and from other networks.", Theme.Warning, "Sign in"))
                SignInRequested?.Invoke();
            return;
        }

        if (online.Error is not { } error || ReferenceEquals(error, _dismissedOnlineError))
            return;
        if (error is PsnException { NeedsSignIn: true })
        {
            if (Widgets.Notice("online-error", Icons.User, StreamEndMessages.SignInAgain, Theme.Warning, "Sign in"))
                SignInRequested?.Invoke();
        }
        else if (Widgets.Notice("online-error", Icons.CircleAlert, $"Could not get your consoles from PlayStation Network: {error.Message}", Theme.Danger, "Try again"))
        {
            _dismissedOnlineError = error;
            online.Refresh();
        }
    }

    private void DrawSharingNotices(IReadOnlyList<ConsoleEntry> entries)
    {
        var sharing = _services.Sharing;
        if (sharing.Error is { } error && Widgets.Notice("share-error", Icons.CircleAlert, $"Could not share the console: {error}", Theme.Danger, closable: true))
            sharing.ClearError();
        if (sharing.HostId is not { } hostId)
            return;

        var name = entries.FirstOrDefault(e => e.HostId == hostId)?.Name ?? hostId;
        if (Widgets.Notice("sharing", Icons.Share, SharingMessage(name, sharing.ShareAddresses, sharing.ClientCount), Theme.Text, "Stop sharing"))
            sharing.Stop();
        if (sharing.WatchableSession is { } session
            && Widgets.Notice("watch", Icons.Eye, $"Your friend is playing on {name}. You can watch without taking part.", Theme.Success, "Watch"))
        {
            WatchRequested?.Invoke(session, name);
        }
    }

    private void DrawUpdateNotice()
    {
        var updater = _services.Updater;
        var version = updater.AvailableVersion;
        switch (updater.State)
        {
            case UpdateState.Available:
                if (Widgets.Notice("update", Icons.Download, $"Ignite {version} is available.", Theme.Text, "Download"))
                    updater.Download();
                break;
            case UpdateState.Downloading:
                Widgets.Notice("update", Icons.Download, $"Downloading Ignite {version}... {updater.Progress}%", Theme.TextMuted);
                break;
            case UpdateState.Ready:
                if (Widgets.Notice("update", Icons.RotateCw, $"Ignite {version} is ready. Restart now, or it installs the next time Ignite starts.", Theme.Success, "Restart now"))
                    updater.RequestInstall();
                break;
            case UpdateState.Failed:
                if (Widgets.Notice("update", Icons.CircleAlert, $"Could not download Ignite {version}: {updater.Error}", Theme.Danger, "Try again"))
                    updater.Download();
                break;
        }
    }

    internal static string SharingMessage(string name, IReadOnlyList<IPAddress> addresses, int clients)
    {
        var connected = clients switch
        {
            0 => "No one is connected yet.",
            1 => "1 computer is connected.",
            _ => $"{clients} computers are connected.",
        };
        if (addresses.Count == 0)
            return $"Sharing {name}, but this computer is only on your home network. Connect it and your friend's computer to the same VPN (for example Radmin VPN, Tailscale or ZeroTier). {connected}";

        // Addresses get a line of their own because text wrapping may break them at a dot.
        return $"Sharing {name}. {connected}\n"
            + "On your friend's computer, choose \"Can't find your console?\" when pairing in Ignite and enter:\n"
            + string.Join("  or  ", addresses) + "\n"
            + "Then open Pair Device on the PS5 and tell them the code.";
    }

    private void DrawEmptyState()
    {
        Widgets.Space(72);
        if (_services.Online.Loading)
        {
            Widgets.Progress("Looking for your consoles on PlayStation Network...", centered: true);
            return;
        }

        var signedIn = _services.Internet.Available;
        Widgets.Centered(Icons.Gamepad, 40, Theme.TextFaint);
        Widgets.Space(10);
        Widgets.Centered("No consoles yet", 24, bold: true);
        Widgets.Space(2);
        Widgets.CenteredParagraph(
            signedIn
                ? "PlayStation Network lists no PS5 for this account. You can pair one on this network instead."
                : "Sign in to PlayStation Network to see your consoles, or pair one on this network.",
            480, 18);
        Widgets.Space(20);

        const string signIn = "Sign in";
        var pair = $"{Icons.Plus}  Pair a console";
        var spacing = Theme.Dp(10);
        var width = Widgets.ButtonWidth(pair, textSize: 18) + (signedIn ? 0 : Widgets.ButtonWidth(signIn, textSize: 18) + spacing);
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + MathF.Max(0, (ImGui.GetContentRegionAvail().X - width) / 2));
        if (!signedIn)
        {
            if (Widgets.Button(signIn, ButtonKind.Primary, height: Theme.Dp(ActionHeight), textSize: 18))
                SignInRequested?.Invoke();
            ImGui.SameLine(0, spacing);
        }

        if (Widgets.Button(pair, signedIn ? ButtonKind.Primary : ButtonKind.Secondary, height: Theme.Dp(ActionHeight), textSize: 18))
            PairRequested?.Invoke();
    }

    private void DrawGrid(IReadOnlyList<PlayableConsole> consoles)
    {
        var spacing = Theme.Dp(20);
        var available = ImGui.GetContentRegionAvail().X;
        var columns = Math.Clamp((int)((available + spacing) / (Theme.Dp(CardWidth) + spacing)), 1, 3);
        var size = new Vector2(MathF.Min(Theme.Dp(440), (available - (spacing * (columns - 1))) / columns), Theme.Dp(CardHeight));
        for (var i = 0; i < consoles.Count; i++)
        {
            if (i % columns != 0)
                ImGui.SameLine(0, spacing);
            else if (i > 0)
                ImGui.Dummy(new Vector2(0, spacing - ImGui.GetStyle().ItemSpacing.Y));
            DrawCard(consoles[i], size);
        }
    }

    private void DrawCard(PlayableConsole console, Vector2 size)
    {
        var status = ConsoleStatus.For(console, _wake.HostId == console.Id);
        var tone = ToneColor(status.Tone);
        var padding = Theme.Dp(24);
        var rounding = Theme.Dp(18);

        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(padding));
        ImGui.BeginChild(console.Id, size, ImGuiChildFlags.AlwaysUseWindowPadding, ImGuiWindowFlags.NoBackground | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse);
        ImGui.PopStyleVar();

        var drawList = ImGui.GetWindowDrawList();
        var origin = ImGui.GetWindowPos();
        var hovered = ImGui.IsWindowHovered(ImGuiHoveredFlags.ChildWindows);
        LauncherGraphics.RoundedGradient(drawList, origin, origin + size, Theme.HomeSurfaceTop, Theme.HomeSurface, rounding);
        drawList.AddRect(origin, origin + size, Theme.U32(Theme.WithAlpha(Theme.HomeBorder, 0.8f)), rounding, ImDrawFlags.None, Theme.Dp(1));
        ConsoleArt.Draw(drawList, origin + Theme.Dp(24, 30), Theme.Dp(112), status.Tone == StatusTone.Offline ? 0.28f : 1);

        if (console.Local is { } local)
        {
            ImGui.SetCursorPos(new Vector2(size.X - Theme.Dp(16 + 32), Theme.Dp(18)));
            if (Widgets.IconButton(Icons.EllipsisVertical, "menu", "More options", 32))
                ImGui.OpenPopup("console-menu");
            DrawMenu(local);
        }

        var textLeft = Theme.Dp(116);
        ImGui.SetCursorPos(new Vector2(textLeft, Theme.Dp(34)));
        ImGui.PushFont(Theme.SemiBold, 22);
        var name = Widgets.Ellipsize(console.Name, size.X - textLeft - Theme.Dp(44));
        ImGui.PopFont();
        Widgets.Text(name, 22, bold: true, wrap: false);
        if (ImGui.IsItemHovered())
            ImGui.SetItemTooltip(console.Name);
        ImGui.SetCursorPos(new Vector2(textLeft, Theme.Dp(70)));
        Widgets.Text("PS5", 16, Theme.TextMuted);
        ImGui.SetCursorPos(new Vector2(textLeft, Theme.Dp(108)));
        Widgets.Dot(tone, 5);
        ImGui.SameLine(0, Theme.Dp(8));
        Widgets.Text(status.Label, 16, tone, wrap: false);
        if (status.Detail is not null)
            ImGui.SetItemTooltip(status.Detail);

        ImGui.SetCursorPos(new Vector2(padding, size.Y - padding - Theme.Dp(ActionHeight)));
        DrawAction(console, status.Action);
        if (hovered || ImGui.IsItemFocused())
            drawList.AddRect(origin, origin + size, Theme.U32(Theme.WithAlpha(Theme.Selection, 0.7f)), rounding, ImDrawFlags.None, Theme.Dp(1.2f));
        ImGui.EndChild();
    }

    private void DrawMenu(ConsoleEntry entry)
    {
        if (!Widgets.BeginMenu("console-menu", 240))
            return;
        if (entry.Registered)
            DrawPairedMenu(entry);
        // Pairing makes connections at home faster and lets Ignite wake the console without PSN.
        else if (Widgets.MenuItem(Icons.Plus, "Pair on this network"))
            PairRequested?.Invoke();
        Widgets.EndMenu();
    }

    private void DrawPairedMenu(ConsoleEntry entry)
    {
        var sharing = _services.Sharing;
        if (sharing.HostId == entry.HostId)
        {
            if (Widgets.MenuItem(Icons.Share, "Stop sharing"))
                sharing.Stop();
        }
        else if (Widgets.MenuItem(Icons.Share, "Share with a friend", enabled: entry.Address is not null))
        {
            sharing.Share(entry);
        }

        if (Widgets.MenuItem(Icons.Trash, "Forget this console"))
            _forget.Request(entry.HostId, entry.Name);
    }

    private void DrawAction(PlayableConsole console, ConsoleAction action)
    {
        switch (action)
        {
            case ConsoleAction.Play when _services.Consoles.Find(console.Id) is { } stored:
                if (Widgets.Button($"{Icons.Play}  Play", ButtonKind.Primary, Widgets.Fill, height: Theme.Dp(ActionHeight), textSize: 18))
                    PlayRequested?.Invoke(console.Local!, stored);
                break;
            case ConsoleAction.WakeAndPlay:
                if (Widgets.Button($"{Icons.Power}  Turn on and play", ButtonKind.Primary, Widgets.Fill, height: Theme.Dp(ActionHeight), textSize: 18))
                    _wake.Begin(console.Id);
                break;
            case ConsoleAction.PlayOverInternet:
                if (Widgets.Button($"{Icons.Play}  Play", ButtonKind.Primary, Widgets.Fill, height: Theme.Dp(ActionHeight), textSize: 18))
                    InternetPlayRequested?.Invoke(console.Online!);
                ImGui.SetItemTooltip("Connects through PlayStation Network");
                break;
            case ConsoleAction.Waking:
                if (Widgets.Button("Cancel", ButtonKind.Secondary, Widgets.Fill, height: Theme.Dp(ActionHeight), textSize: 18))
                    _wake.Cancel();
                break;
            default:
                Widgets.Button("Not available", ButtonKind.Secondary, Widgets.Fill, enabled: false, height: Theme.Dp(ActionHeight), textSize: 18);
                break;
        }
    }

    private void UpdateWake(IReadOnlyList<ConsoleEntry> entries)
    {
        if (_wake.HostId is not { } hostId)
            return;
        var entry = entries.FirstOrDefault(e => e.HostId == hostId);
        var stored = _services.Consoles.Find(hostId);
        if (stored is null)
        {
            _wake.Cancel();
            return;
        }

        switch (_wake.Update(entry))
        {
            case WakeStep.SendWakeup:
                var credential = WakeupCredential.FromRegistKey(stored.ToCredentials().RegistKey);
                _wakeJob.Run(() => _services.Browser.WakeAsync(entry!.Address!, credential));
                break;
            case WakeStep.Launch:
                PlayRequested?.Invoke(entry!, stored);
                break;
            case WakeStep.TimedOut:
                _notice = $"{stored.Nickname} did not turn on. Press the PS button on its controller, then try again.";
                break;
        }
    }

    private static Vector4 ToneColor(StatusTone tone) => tone switch
    {
        StatusTone.Ready => Theme.Success,
        StatusTone.Resting => Theme.Warning,
        StatusTone.Working or StatusTone.Remote => Theme.Text,
        _ => Theme.TextFaint,
    };
}
