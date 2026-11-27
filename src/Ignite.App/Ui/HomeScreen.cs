using System.Net;
using System.Numerics;
using Hexa.NET.ImGui;
using Ignite.Core.Consoles;
using Ignite.Core.Updates;
using Ignite.Protocol.Discovery;
using Ignite.Psn.RemotePlay;
using Ignite.Relay;

namespace Ignite.App.Ui;

/// <summary>The launcher: one card per paired console with a single main action.</summary>
internal sealed class HomeScreen
{
    private readonly AppServices _services;
    private readonly ForgetConsoleDialog _forget;
    private readonly WakeAndPlay _wake = new();
    private readonly BackgroundJob _wakeJob = new();
    private readonly InternetPanel _internet;
    private string? _notice;

    public HomeScreen(AppServices services, ForgetConsoleDialog forget)
    {
        _services = services;
        _forget = forget;
        _internet = new InternetPanel(services.Internet);
        _internet.PlayRequested += console => InternetPlayRequested?.Invoke(console);
    }

    public event Action<ConsoleEntry, StoredConsole>? PlayRequested;

    public event Action? PairRequested;

    /// <summary>The user wants to watch a friend's stream of the shared console.</summary>
    public event Action<IRelayedSession, string>? WatchRequested;

    /// <summary>The user wants to play a console on another network through PSN.</summary>
    public event Action<PsnConsole>? InternetPlayRequested;

    public void ShowNotice(string message) => _notice = message;

    public void Draw()
    {
        var entries = _services.Browser.Snapshot();
        UpdateWake(entries);
        _services.Sharing.Follow(entries);

        Widgets.BeginColumn("home", 1120);
        Widgets.Space(24);
        var paired = entries.Where(e => e.Registered).ToList();
        Widgets.Title("Your consoles");
        Widgets.Muted(paired.Count == 0 ? "Pair your PS5 to get started." : "Pick a console to start playing.");
        Widgets.Space(6);
        DrawBanners(entries);

        if (paired.Count == 0)
            DrawEmptyState();
        else
            DrawGrid(paired);

        _internet.Draw();
        _forget.Draw();
        Widgets.Space(40);
        Widgets.EndColumn();
    }

    private void DrawBanners(IReadOnlyList<ConsoleEntry> entries)
    {
        foreach (var problem in _services.StartupProblems)
            Widgets.Banner(problem, Icons.CircleAlert, problem, Theme.Danger);
        if (_notice is not null && Widgets.Banner("notice", Icons.Info, _notice, Theme.TextMuted, "Dismiss"))
            _notice = null;
        if (_wakeJob.Error is { } error && Widgets.Banner("wake-error", Icons.CircleAlert, $"Could not wake the console: {error}", Theme.Danger, "Dismiss"))
            _wakeJob.ClearError();
        DrawSharingBanners(entries);
        DrawUpdateBanner();

        var found = entries.FirstOrDefault(e => !e.Registered && e.State == ConsoleState.Ready);
        if (found is not null && Widgets.Banner("found", Icons.Sparkles, $"New PS5 found on your network: {found.Name}", Theme.Accent, "Pair"))
            PairRequested?.Invoke();
    }

    private void DrawSharingBanners(IReadOnlyList<ConsoleEntry> entries)
    {
        var sharing = _services.Sharing;
        if (sharing.Error is { } error && Widgets.Banner("share-error", Icons.CircleAlert, $"Could not share the console: {error}", Theme.Danger, "Dismiss"))
            sharing.ClearError();
        if (sharing.HostId is not { } hostId)
            return;

        var name = entries.FirstOrDefault(e => e.HostId == hostId)?.Name ?? hostId;
        if (Widgets.Banner("sharing", Icons.Share, SharingMessage(name, sharing.ShareAddresses, sharing.ClientCount), Theme.Accent, "Stop sharing"))
            sharing.Stop();
        if (sharing.WatchableSession is { } session
            && Widgets.Banner("watch", Icons.Eye, $"Your friend is playing on {name}. You can watch without taking part.", Theme.Success, "Watch"))
        {
            WatchRequested?.Invoke(session, name);
        }
    }

    private void DrawUpdateBanner()
    {
        var updater = _services.Updater;
        var version = updater.AvailableVersion;
        switch (updater.State)
        {
            case UpdateState.Available:
                if (Widgets.Banner("update", Icons.Download, $"Ignite {version} is available.", Theme.Accent, "Download"))
                    updater.Download();
                break;
            case UpdateState.Downloading:
                Widgets.Banner("update", Icons.Download, $"Downloading Ignite {version}... {updater.Progress}%", Theme.Accent);
                break;
            case UpdateState.Ready:
                if (Widgets.Banner("update", Icons.RotateCw, $"Ignite {version} is ready. Restart now, or it installs the next time Ignite starts.", Theme.Success, "Restart now"))
                    updater.RequestInstall();
                break;
            case UpdateState.Failed:
                if (Widgets.Banner("update", Icons.CircleAlert, $"Could not download Ignite {version}: {updater.Error}", Theme.Danger, "Try again"))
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
        Widgets.Space(30);
        Widgets.BeginCard("empty");
        Widgets.Space(16);
        Widgets.Centered(Icons.Gamepad, Theme.HeroSize, Theme.TextMuted);
        Widgets.Space(6);
        Widgets.Centered("No consoles yet", Theme.HeadingSize, bold: true);
        Widgets.Centered("Pair your PS5 once and it shows up here.", color: Theme.TextMuted);
        Widgets.Space(14);
        var width = Theme.Dp(240);
        ImGui.SetCursorPosX((ImGui.GetWindowWidth() - width) / 2);
        if (Widgets.Button($"{Icons.Plus}  Pair a console", ButtonKind.Primary, width))
            PairRequested?.Invoke();
        Widgets.Space(16);
        Widgets.EndCard();
    }

    private void DrawGrid(List<ConsoleEntry> paired)
    {
        var size = Theme.Dp(300, 360);
        var spacing = Theme.Dp(20);
        var columns = Math.Max(1, (int)((ImGui.GetContentRegionAvail().X + spacing) / (size.X + spacing)));
        for (var i = 0; i <= paired.Count; i++)
        {
            if (i % columns != 0)
                ImGui.SameLine(0, spacing);
            else if (i > 0)
                ImGui.Dummy(new Vector2(0, spacing - ImGui.GetStyle().ItemSpacing.Y));

            if (i < paired.Count)
            {
                var stored = _services.Consoles.Find(paired[i].HostId);
                if (stored is not null)
                    DrawCard(paired[i], stored, size);
            }
            else if (Widgets.Tile("add-console", Icons.Plus, "Pair a console", size))
            {
                PairRequested?.Invoke();
            }
        }
    }

    private void DrawCard(ConsoleEntry entry, StoredConsole stored, Vector2 size)
    {
        var status = ConsoleStatus.For(entry, _wake.HostId == entry.HostId);
        var tone = ToneColor(status.Tone);

        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Theme.Dp(20, 20));
        ImGui.BeginChild(entry.HostId, size, ImGuiChildFlags.AlwaysUseWindowPadding | ImGuiChildFlags.Borders, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse);
        ImGui.PopStyleVar();

        var drawList = ImGui.GetWindowDrawList();
        var origin = ImGui.GetWindowPos();
        var artMin = origin + Theme.Dp(8, 8);
        var artMax = new Vector2(origin.X + size.X - Theme.Dp(8), origin.Y + Theme.Dp(170));
        drawList.AddRectFilled(artMin, artMax, Theme.U32(Theme.SurfaceRaised), Theme.Dp(12));
        var artCenter = (artMin + artMax) / 2;
        drawList.AddCircleFilled(artCenter, Theme.Dp(58), Theme.U32(Theme.WithAlpha(tone, 0.10f)));
        drawList.AddCircleFilled(artCenter, Theme.Dp(42), Theme.U32(Theme.WithAlpha(tone, 0.10f)));
        Widgets.DrawCentered(drawList, Theme.Regular, 56, artCenter, Theme.Text, Icons.Gamepad);

        ImGui.SetCursorPos(new Vector2(size.X - Theme.Dp(56), Theme.Dp(16)));
        if (Widgets.IconButton(Icons.EllipsisVertical, "menu", "More options"))
            ImGui.OpenPopup("console-menu");
        DrawMenu(entry);

        ImGui.SetCursorPosY(Theme.Dp(186));
        Widgets.Text(entry.Name, Theme.HeadingSize, bold: true);
        Widgets.Dot(tone);
        ImGui.SameLine(0, Theme.Dp(8));
        Widgets.Text(status.Label, Theme.SmallSize + 1, tone, bold: true);
        if (status.Detail is not null)
            Widgets.Text(status.Detail, Theme.SmallSize, Theme.TextMuted);

        ImGui.SetCursorPosY(size.Y - Theme.Dp(20 + 44));
        DrawAction(entry, stored, status.Action);
        ImGui.EndChild();
    }

    private void DrawMenu(ConsoleEntry entry)
    {
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Theme.Dp(8, 8));
        if (ImGui.BeginPopup("console-menu"))
        {
            var sharing = _services.Sharing;
            if (sharing.HostId == entry.HostId)
            {
                if (ImGui.Selectable($"{Icons.Share}  Stop sharing"))
                    sharing.Stop();
            }
            else if (ImGui.Selectable($"{Icons.Share}  Share with a friend", false, entry.Address is null ? ImGuiSelectableFlags.Disabled : ImGuiSelectableFlags.None))
            {
                sharing.Share(entry);
            }

            if (ImGui.Selectable($"{Icons.Trash}  Forget this console"))
                _forget.Request(entry.HostId, entry.Name);
            ImGui.EndPopup();
        }

        ImGui.PopStyleVar();
    }

    private void DrawAction(ConsoleEntry entry, StoredConsole stored, ConsoleAction action)
    {
        switch (action)
        {
            case ConsoleAction.Play:
                if (Widgets.Button($"{Icons.Play}  Play", ButtonKind.Primary, Widgets.Fill))
                    PlayRequested?.Invoke(entry, stored);
                break;
            case ConsoleAction.WakeAndPlay:
                if (Widgets.Button($"{Icons.Power}  Turn on and play", ButtonKind.Primary, Widgets.Fill))
                    _wake.Begin(entry.HostId);
                break;
            case ConsoleAction.Waking:
                if (Widgets.Button("Cancel", ButtonKind.Secondary, Widgets.Fill))
                    _wake.Cancel();
                break;
            default:
                Widgets.Button("Not available", ButtonKind.Secondary, Widgets.Fill, enabled: false);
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
        StatusTone.Working => Theme.Accent,
        _ => Theme.TextFaint,
    };
}
