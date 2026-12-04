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
    Settings,
    Pair,
}

/// <summary>The window chrome (background, top bar) and navigation between the launcher pages.</summary>
internal sealed class Shell
{
    private const float TopBarHeight = 64;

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

        if (Page != Page.Setup)
            DrawTopBar();

        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Theme.Dp(28, 0));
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
                _home.Draw();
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

    private void DrawTopBar()
    {
        const float button = 36;
        var height = Theme.Dp(TopBarHeight);
        var middle = height / 2;
        var margin = Theme.Dp(24);
        ImGui.SetCursorPos(new Vector2(margin, middle - Theme.Dp(13)));
        Logo.Draw(26);
        ImGui.SameLine(0, Theme.Dp(10));
        ImGui.SetCursorPosY(middle - Theme.Dp(11));
        Widgets.Text("Ignite", 18, bold: true);

        var settingsX = ImGui.GetWindowWidth() - margin - Theme.Dp(button);
        ImGui.SetCursorPos(new Vector2(settingsX, middle - Theme.Dp(button / 2)));
        if (Widgets.IconButton(Icons.Settings, "settings", "Settings", button, active: Page == Page.Settings))
            Page = Page == Page.Settings ? Page.Home : Page.Settings;

        if (_services.Account.AccountId is null)
        {
            const string label = "Sign in";
            ImGui.SetCursorPos(new Vector2(settingsX - Theme.Dp(10) - Widgets.ButtonWidth(label, small: true), middle - (Widgets.ButtonHeight(small: true) / 2)));
            if (Widgets.Button(label, small: true))
                OpenSettings(SettingsSection.Account);
        }
        else
        {
            ImGui.SetCursorPos(new Vector2(settingsX - Theme.Dp(button + 4), middle - Theme.Dp(button / 2)));
            if (Widgets.IconButton(Icons.User, "account", "PlayStation Network account", button))
                OpenSettings(SettingsSection.Account);
        }

        ImGui.SetCursorPos(new Vector2(0, height));
    }

    private static void DrawBackground(ImGuiViewportPtr viewport)
    {
        var drawList = ImGui.GetBackgroundDrawList(viewport);
        var min = viewport.Pos;
        var max = viewport.Pos + viewport.Size;
        drawList.AddRectFilled(min, max, Theme.U32(Theme.Background));
        var glow = Theme.U32(Theme.BackgroundGlow);
        var clear = Theme.U32(Theme.Background);
        drawList.AddRectFilledMultiColor(min, new Vector2(max.X, min.Y + viewport.Size.Y * 0.7f), glow, glow, clear, clear);
    }
}
