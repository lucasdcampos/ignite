using System.Numerics;
using Hexa.NET.ImGui;
using Ignite.App.Streaming;
using Ignite.Core.Consoles;
using Ignite.Psn.RemotePlay;
using Ignite.Relay;

namespace Ignite.App.Ui;

internal enum Page
{
    Setup,
    Home,
    Consoles,
    Settings,
    Pair,
}

/// <summary>The launcher background, sidebar and navigation between pages.</summary>
internal sealed class Shell
{
    private readonly AppServices _services;
    private readonly SignInPanel _signIn;
    private readonly PairingPanel _pairing;
    private readonly SetupScreen _setup;
    private readonly HomeScreen _home;
    private readonly SettingsScreen _settings;
    private readonly PairScreen _pair;
    private StreamController? _reportedStream;

    public Shell(AppServices services)
    {
        _services = services;
        _signIn = new SignInPanel(services);
        _pairing = new PairingPanel(services);
        var forget = new ForgetConsoleDialog(services);
        _setup = new SetupScreen(services, _signIn);
        _home = new HomeScreen(services, forget);
        _settings = new SettingsScreen(services, _signIn, forget);
        _pair = new PairScreen(services, _signIn, _pairing);

        _setup.Finished += () => Page = Page.Home;
        _home.PlayRequested += (entry, console) => PlayRequested?.Invoke(entry, console);
        _home.PairRequested += OpenPairing;
        _home.WatchRequested += (session, name) => WatchRequested?.Invoke(session, name);
        _home.InternetPlayRequested += console => InternetPlayRequested?.Invoke(console);
        _home.SignInRequested += () => OpenSettings(SettingsSection.Account);
        _settings.BackRequested += () => Page = Page.Home;
        _settings.PairRequested += OpenPairing;
        _settings.SetupRequested += () =>
        {
            _setup.Restart();
            Page = Page.Setup;
        };
        _pair.BackRequested += () => Page = Page.Home;
        Page = services.NeedsSetup ? Page.Setup : Page.Home;
    }

    public event Action<ConsoleEntry, StoredConsole>? PlayRequested;

    public event Action<IRelayedSession, string>? WatchRequested;

    public event Action<PsnConsole>? InternetPlayRequested;

    public Page Page { get; private set; }

    public void Draw(StreamController? lastStream)
    {
        _home.Update();
        ReportStreamEnd(lastStream);
        var viewport = ImGui.GetMainViewport();
        DrawBackground(viewport);

        ImGui.SetNextWindowPos(viewport.WorkPos);
        ImGui.SetNextWindowSize(viewport.WorkSize);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        ImGui.Begin("Ignite", ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoBackground | ImGuiWindowFlags.NoBringToFrontOnFocus);
        ImGui.PopStyleVar();

        var sidebar = Page == Page.Setup ? 0 : Theme.Dp(viewport.WorkSize.X < Theme.Dp(1100) ? 80 : 272);
        if (sidebar > 0)
            DrawSidebar(sidebar, viewport.WorkSize.Y);

        ImGui.SetCursorPos(new Vector2(sidebar, 0));
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Theme.Dp(Page == Page.Setup ? 28 : sidebar > Theme.Dp(80) ? 32 : 24, 0));
        ImGui.BeginChild("content", Vector2.Zero, ImGuiChildFlags.AlwaysUseWindowPadding, ImGuiWindowFlags.NoBackground);
        ImGui.PopStyleVar();
        HandleBackShortcut();
        switch (Page)
        {
            case Page.Setup:
                _setup.Draw();
                break;
            case Page.Settings:
                _settings.Draw();
                break;
            case Page.Pair:
                _pair.Draw();
                break;
            default:
                _home.Draw(showWelcome: Page == Page.Home);
                break;
        }

        ImGui.EndChild();
        ImGui.End();
    }

    private void OpenPairing()
    {
        _pairing.Reset();
        Page = Page.Pair;
    }

    private void ReportStreamEnd(StreamController? stream)
    {
        if (stream is not { State: StreamState.Ended, Message: { } message } || ReferenceEquals(stream, _reportedStream))
            return;
        _reportedStream = stream;
        _home.ShowNotice(message);
    }

    /// <summary>Escape or the gamepad's Circle button goes back from the secondary pages.</summary>
    private void HandleBackShortcut()
    {
        if (Page is not (Page.Settings or Page.Pair) || ImGui.IsAnyItemActive() || ImGui.IsPopupOpen("", ImGuiPopupFlags.AnyPopupId))
            return;
        if (ImGui.IsKeyPressed(ImGuiKey.Escape, false) || ImGui.IsKeyPressed(ImGuiKey.GamepadFaceRight, false))
            Page = Page.Home;
    }

    private void OpenSettings(SettingsSection section)
    {
        _settings.Section = section;
        Page = Page.Settings;
    }

    private void DrawSidebar(float width, float height)
    {
        var expanded = width > Theme.Dp(80);
        ImGui.SetCursorPos(Vector2.Zero);
        ImGui.BeginChild("sidebar", new Vector2(width, height), ImGuiChildFlags.None,
            ImGuiWindowFlags.NoBackground | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse);
        var draw = ImGui.GetWindowDrawList();
        var origin = ImGui.GetWindowPos();
        draw.AddRectFilled(origin, origin + new Vector2(width, height), Theme.U32(Theme.WithAlpha(Theme.HomeBackground, 0.8f)));
        draw.AddLine(origin + new Vector2(width - 1, 0), origin + new Vector2(width - 1, height), Theme.U32(Theme.WithAlpha(Theme.HomeBorder, 0.55f)));
        ImGui.SetCursorPos(Theme.Dp(expanded ? 36 : 24, 32));
        Logo.Draw(36);
        if (expanded)
        {
            ImGui.SameLine(0, Theme.Dp(10));
            Widgets.Text("Ignite", 26, bold: true);
        }

        ImGui.SetCursorPos(Theme.Dp(16, 112));
        DrawNavItem("", "Home", Page.Home, width, expanded);
        DrawNavItem(Icons.Monitor, "Consoles", Page.Consoles, width, expanded);
        DrawNavItem(Icons.Settings, "Settings", Page.Settings, width, expanded);

        var accountY = height - Theme.Dp(88);
        draw.AddLine(origin + new Vector2(Theme.Dp(24), accountY - Theme.Dp(18)), origin + new Vector2(width - Theme.Dp(24), accountY - Theme.Dp(18)), Theme.U32(Theme.HomeBorder));
        ImGui.SetCursorPos(new Vector2(Theme.Dp(16), accountY));
        var accountStart = ImGui.GetCursorScreenPos();
        if (ImGui.InvisibleButton("account", new Vector2(width - Theme.Dp(32), Theme.Dp(54)), ImGuiButtonFlags.EnableNav))
            OpenSettings(SettingsSection.Account);
        var center = accountStart + Theme.Dp(24, 27);
        draw.AddCircleFilled(center, Theme.Dp(19), Theme.U32(ImGui.IsItemHovered() ? Theme.SurfaceRaisedHover : Theme.SurfaceRaised));
        if (ImGui.IsItemFocused())
            draw.AddCircle(center, Theme.Dp(20), Theme.U32(Theme.Selection));
        Widgets.DrawCentered(draw, Theme.Regular, 22, center, Theme.TextMuted, Icons.User);
        if (expanded)
        {
            var signedIn = _services.Account.AccountId is not null;
            ImGui.SetCursorPos(new Vector2(Theme.Dp(68), accountY + Theme.Dp(9)));
            ImGui.PushFont(Theme.SemiBold, 16);
            var name = Widgets.Ellipsize(_services.Account.OnlineName ?? (signedIn ? "PlayStation" : "Sign in"), width - Theme.Dp(84));
            ImGui.PopFont();
            Widgets.Text(name, 16, bold: true, wrap: false);
            ImGui.SetCursorPos(new Vector2(Theme.Dp(68), accountY + Theme.Dp(33)));
            Widgets.Dot(_services.Internet.Available ? Theme.Success : Theme.TextFaint, 3);
            ImGui.SameLine(0, Theme.Dp(6));
            Widgets.Text(_services.Internet.Available ? "Connected" : "PSN account", 13, Theme.TextMuted, wrap: false);
        }

        var current = _services.Updater.CurrentVersion;
        var version = current is not null ? $"v{current}" : "dev";
        ImGui.PushFont(Theme.Regular, Theme.CaptionSize);
        var label = Widgets.Ellipsize(version, width - Theme.Dp(32));
        var labelWidth = ImGui.CalcTextSize(label).X;
        ImGui.PopFont();
        ImGui.SetCursorPos(new Vector2(expanded ? Theme.Dp(24) : (width - labelWidth) / 2, height - Theme.Dp(24)));
        Widgets.Text(label, Theme.CaptionSize, Theme.TextFaint, wrap: false);
        ImGui.SetItemTooltip(current is null ? "Development build. Automatic updates are off." : $"Ignite {current}");

        ImGui.EndChild();
    }

    private void DrawNavItem(string icon, string label, Page page, float width, bool expanded)
    {
        ImGui.SetCursorPosX(Theme.Dp(16));
        var start = ImGui.GetCursorScreenPos();
        var size = new Vector2(width - Theme.Dp(32), Theme.Dp(50));
        ImGui.PushStyleColor(ImGuiCol.Header, Vector4.Zero);
        ImGui.PushStyleColor(ImGuiCol.HeaderHovered, Vector4.Zero);
        ImGui.PushStyleColor(ImGuiCol.HeaderActive, Vector4.Zero);
        if (ImGui.Selectable($"##{label}", Page == page, ImGuiSelectableFlags.None, size))
            Page = page;
        ImGui.PopStyleColor(3);
        var draw = ImGui.GetWindowDrawList();
        var selected = Page == page;
        if (selected)
            LauncherGraphics.RoundedGradient(draw, start, start + size,
                new Vector4(0.13f, 0.18f, 0.27f, 1), new Vector4(0.1f, 0.12f, 0.16f, 1), Theme.Dp(12), horizontal: true);
        else if (ImGui.IsItemHovered())
            draw.AddRectFilled(start, start + size, Theme.U32(Theme.SurfaceHover), Theme.Dp(12));
        var color = selected ? Theme.Text : Theme.TextMuted;
        var center = start + new Vector2(Theme.Dp(expanded ? 27 : 24), size.Y / 2);
        if (page == Page.Home)
            DrawHomeIcon(draw, center, color);
        else
            Widgets.DrawCentered(draw, Theme.Regular, 23, center, color, icon);
        if (expanded)
        {
            ImGui.PushFont(Theme.SemiBold, 18);
            draw.AddText(start + Theme.Dp(54, 16), Theme.U32(color), label);
            ImGui.PopFont();
        }
        else
            ImGui.SetItemTooltip(label);
    }

    private static void DrawHomeIcon(ImDrawListPtr draw, Vector2 center, Vector4 color)
    {
        draw.PathLineTo(center + Theme.Dp(-9, -1));
        draw.PathLineTo(center + Theme.Dp(0, -9));
        draw.PathLineTo(center + Theme.Dp(9, -1));
        draw.PathLineTo(center + Theme.Dp(9, 9));
        draw.PathLineTo(center + Theme.Dp(3, 9));
        draw.PathLineTo(center + Theme.Dp(3, 2));
        draw.PathLineTo(center + Theme.Dp(-3, 2));
        draw.PathLineTo(center + Theme.Dp(-3, 9));
        draw.PathLineTo(center + Theme.Dp(-9, 9));
        draw.PathStroke(Theme.U32(color), ImDrawFlags.Closed, Theme.Dp(1.6f));
    }

    private static void DrawBackground(ImGuiViewportPtr viewport)
    {
        var drawList = ImGui.GetBackgroundDrawList(viewport);
        var min = viewport.Pos;
        var max = viewport.Pos + viewport.Size;
        var clear = Theme.U32(Theme.HomeBackground);
        drawList.AddRectFilledMultiColor(min, max, Theme.U32(Theme.HomeTopLeft), Theme.U32(Theme.HomeTopRight), clear, clear);
    }
}
