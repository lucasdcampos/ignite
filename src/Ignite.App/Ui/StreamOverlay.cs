using System.Numerics;
using Hexa.NET.ImGui;
using Hexa.NET.SDL3;
using Ignite.App.Audio;
using Ignite.App.Streaming;
using Ignite.Core.Settings;

namespace Ignite.App.Ui;

/// <summary>Everything drawn over the video: the connecting screen, the stream controls and settings, and the passcode prompt.</summary>
internal sealed class StreamOverlay
{
    private const string PasscodeId = "passcode";

    private readonly SettingsStore _settings;
    private readonly OverlayVisibility _controls = new();
    private readonly StreamToolbar _toolbar = new();
    private readonly StreamPanel _panel;
    private StreamController? _stream;
    private string _passcode = "";

    public StreamOverlay(SettingsStore settings)
    {
        _settings = settings;
        _panel = new StreamPanel(settings);
        _panel.RestartRequested += () => RestartRequested?.Invoke();
        _panel.DisconnectRequested += Disconnect;
    }

    public event Action? FullscreenRequested;

    public event Action? PsButtonPressed;

    /// <summary>The user applied settings that need a new session.</summary>
    public event Action? RestartRequested;

    /// <summary>F2 bypasses the picture filters while playing or watching, once per key press.</summary>
    public void HandleShortcut(in SDLEvent e, bool active)
    {
        if (!active || !PictureEditor.FiltersAvailable || (SDLEventType)e.Type != SDLEventType.KeyDown ||
            e.Key.Repeat != 0 || e.Key.Scancode != SDLScancode.F2)
            return;

        _settings.Save(_settings.Current with { ImageAdjustmentsEnabled = !_settings.Current.ImageAdjustmentsEnabled });
    }

    /// <param name="tab">The tab to open, or null for the one last open.</param>
    public void ToggleSettings(string? tab = null)
    {
        if (_panel.Visible && (tab is null || tab == _panel.Tab))
            _panel.Close();
        else if (_stream is { State: StreamState.Streaming } stream)
            _panel.Open(stream.StartedWith, tab);
    }

    public void Draw(StreamController stream, bool fullscreen)
    {
        var now = ImGui.GetTime();
        if (!ReferenceEquals(stream, _stream))
        {
            _stream = stream;
            _panel.Close();
            _controls.Activity(now);
            _toolbar.Volume = _settings.Current.Volume;
            _toolbar.Muted = _settings.Current.Muted;
        }

        stream.Volume = AudioOutput.Gain(_toolbar.Volume, _toolbar.Muted);
        if (stream.State == StreamState.Connecting)
        {
            DrawConnecting(stream);
        }
        else
        {
            if (stream.ScreenHidden)
                DrawScreenHidden();
            DrawControls(stream, fullscreen, now);
        }

        DrawPasscode(stream);
    }

    /// <summary>The console's name and what is happening, centered on a plain background.</summary>
    private static void DrawConnecting(StreamController stream)
    {
        const string column = "connecting-column";
        var viewport = ImGui.GetMainViewport();
        ImGui.SetNextWindowPos(viewport.WorkPos);
        ImGui.SetNextWindowSize(viewport.WorkSize);
        ImGui.PushStyleColor(ImGuiCol.WindowBg, Theme.Background);
        ImGui.Begin("connecting", ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoBringToFrontOnFocus);
        ImGui.PopStyleColor();

        Widgets.BeginCenteredColumn(column, 440);
        var spinner = Theme.Dp((16 + 2.5f) * 2);
        ImGui.SetCursorPosX((ImGui.GetContentRegionAvail().X - spinner) / 2);
        Widgets.Spinner(16, Theme.Text, 2.5f);
        Widgets.Space(24);
        Widgets.Centered(stream.ConsoleName, Theme.TitleSize - 4, bold: true);
        Widgets.Space(2);
        Widgets.CenteredParagraph(stream.Message ?? "Connecting...", 400);
        Widgets.Space(28);
        var width = Theme.Dp(140);
        ImGui.SetCursorPosX((ImGui.GetContentRegionAvail().X - width) / 2);
        if (Widgets.Button("Cancel", width: width))
            _ = stream.StopAsync();
        Widgets.EndCenteredColumn(column);
        ImGui.End();
    }

    /// <summary>
    /// Says why the picture is a blocked screen, centered at the top of the window. The width is
    /// fixed before the window is drawn: wrapped text in an auto-sized window would shrink it to
    /// one character per line. Only the height follows the text.
    /// </summary>
    internal static void DrawScreenHidden()
    {
        const string message = "Your PS5 hides this screen from Remote Play. Some apps and system screens cannot be streamed.";
        const float maxWidth = 640;
        const float margin = 16;
        const float top = 20;

        var viewport = ImGui.GetMainViewport();
        var padding = Theme.Dp(16, 12);
        ImGui.PushFont(Theme.Regular, Theme.SmallSize);
        var iconWidth = ImGui.CalcTextSize(Icons.Info).X + Theme.Dp(10);
        var textWidth = ImGui.CalcTextSize(message).X;
        ImGui.PopFont();

        // As wide as the text needs, but never wider than the window minus its margins.
        var available = MathF.Max(Theme.Dp(160), viewport.WorkSize.X - Theme.Dp(margin * 2));
        var width = MathF.Min(MathF.Min(Theme.Dp(maxWidth), available), iconWidth + textWidth + (padding.X * 2) + 1);
        // An even number of pixels, so the window centers on a whole pixel.
        width = 2 * MathF.Ceiling(width / 2);
        // Never down into the controls at the bottom.
        var maxHeight = MathF.Max(Theme.Dp(40), viewport.WorkSize.Y - Theme.Dp(top + StreamToolbar.Clearance + margin));

        ImGui.SetNextWindowPos(viewport.WorkPos + new Vector2(viewport.WorkSize.X / 2, Theme.Dp(top)), ImGuiCond.Always, new Vector2(0.5f, 0));
        ImGui.SetNextWindowSizeConstraints(new Vector2(width, 0), new Vector2(width, maxHeight));
        ImGui.PushStyleColor(ImGuiCol.WindowBg, Theme.Overlay);
        ImGui.PushStyleColor(ImGuiCol.Border, Theme.WithAlpha(Theme.Text, 0.08f));
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, padding);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, Theme.Dp(12));
        ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, Theme.Dp(1));
        ImGui.Begin(
            "screen-hidden",
            ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoSavedSettings
            | ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoNav | ImGuiWindowFlags.NoInputs);
        ImGui.PopStyleVar(3);
        ImGui.PopStyleColor(2);
        Widgets.Text(Icons.Info, Theme.SmallSize, Theme.TextMuted);
        // One wrapped text item: every line starts where the first one does, beside the icon.
        ImGui.SameLine(0, Theme.Dp(10));
        Widgets.Text(message, Theme.SmallSize);
        ImGui.End();
    }

    /// <summary>The toolbar shows while the mouse moves; the cursor hides with it.</summary>
    private void DrawControls(StreamController stream, bool fullscreen, double now)
    {
        if (ImGui.GetIO().MouseDelta != Vector2.Zero || ImGui.IsAnyMouseDown())
            _controls.Activity(now);

        var statistics = stream.Statistics();
        _panel.Draw(statistics, stream.StartedWith, stream.ConsoleName, stream.Watching, stream.Watched);

        var opacity = _controls.Opacity(now, _panel.Visible || _toolbar.Engaged);
        if (opacity <= 0)
        {
            ImGui.SetMouseCursor(ImGuiMouseCursor.None);
            return;
        }

        var viewport = ImGui.GetMainViewport();
        var right = _panel.Visible ? StreamPanel.Left : viewport.WorkPos.X + viewport.WorkSize.X;
        var state = new ToolbarState(fullscreen, !stream.Watching, _panel.Visible, statistics, viewport.WorkPos.X, right);
        var action = _toolbar.Draw(state, opacity);
        if (_toolbar.VolumeCommitted)
            _settings.Save(_settings.Current with { Volume = _toolbar.Volume, Muted = _toolbar.Muted });

        switch (action)
        {
            case ToolbarAction.Fullscreen:
                FullscreenRequested?.Invoke();
                break;
            case ToolbarAction.PsButton:
                PsButtonPressed?.Invoke();
                break;
            case ToolbarAction.Settings:
                ToggleSettings();
                break;
            case ToolbarAction.Details:
                ToggleSettings(StreamPanel.DetailsTab);
                break;
            case ToolbarAction.Disconnect or ToolbarAction.DisconnectAndRest:
                Disconnect(action == ToolbarAction.DisconnectAndRest);
                break;
        }
    }

    private void Disconnect(bool rest)
    {
        _panel.Close();
        if (_stream is not null)
            _ = rest ? _stream.PutConsoleToRestAsync() : _stream.StopAsync();
    }

    private void DrawPasscode(StreamController stream)
    {
        if (!stream.PasscodeRequested)
            return;
        if (!ImGui.IsPopupOpen(PasscodeId))
            ImGui.OpenPopup(PasscodeId);
        if (!Widgets.BeginDialog(PasscodeId, 380))
            return;

        Widgets.Heading(stream.PasscodeRetry ? "Wrong passcode" : "Enter your passcode");
        Widgets.Space(2);
        Widgets.Muted(stream.PasscodeRetry ? "Try again with the passcode you use to log in on your PS5." : "Your PS5 asks for the passcode you use to log in on it.", Theme.SmallSize);
        Widgets.Space(12);
        ImGui.PushFont(Theme.SemiBold, 26);
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, Theme.Dp(16, 10));
        ImGui.SetNextItemWidth(Widgets.Fill);
        if (ImGui.IsWindowAppearing())
            ImGui.SetKeyboardFocusHere();
        var submitted = ImGui.InputText("##passcode", ref _passcode, 16, ImGuiInputTextFlags.Password | ImGuiInputTextFlags.CharsDecimal | ImGuiInputTextFlags.EnterReturnsTrue);
        ImGui.PopStyleVar();
        ImGui.PopFont();
        Widgets.Space(16);

        const string cancel = "Cancel";
        const string ok = "Continue";
        Widgets.AlignRight(Widgets.ButtonWidth(cancel) + Widgets.ButtonWidth(ok) + Theme.Dp(8));
        if (Widgets.Button(cancel, ButtonKind.Ghost))
        {
            stream.AnswerPasscode(null);
            ImGui.CloseCurrentPopup();
        }

        ImGui.SameLine(0, Theme.Dp(8));
        if (Widgets.Button(ok, ButtonKind.Primary) || submitted)
        {
            stream.AnswerPasscode(_passcode);
            _passcode = "";
            ImGui.CloseCurrentPopup();
        }

        ImGui.EndPopup();
    }
}
