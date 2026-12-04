using System.Globalization;
using System.Numerics;
using Hexa.NET.ImGui;
using Ignite.App.Streaming;
using Ignite.App.Video;
using Ignite.Core.Settings;

namespace Ignite.App.Ui;

/// <summary>
/// The stream's status and the settings that can be changed while playing, in tabs. Picture
/// settings apply at once; quality settings are fixed for a session, so applying them restarts
/// the stream (docs/protocol/09-stream-connection.md#changing-the-quality). A watched stream has
/// no quality settings: the friend who plays chose them.
/// </summary>
internal sealed class StreamPanel
{
    private const float Width = 480;
    private const float Padding = 20;
    private static readonly string[] PlayingTabs = ["Picture", "Quality", "Details"];
    private static readonly string[] WatchingTabs = ["Picture", "Details"];
    private const string DisconnectMenu = "disconnect-menu";

    private readonly SettingsStore _settings;
    private StreamQuality _quality = new();
    private bool _hardwareDecoding;
    // Height of the buttons at the bottom with the window's padding, measured on the previous frame.
    private float _footerHeight;

    public StreamPanel(SettingsStore settings) => _settings = settings;

    public event Action? RestartRequested;

    /// <summary>The user ends the stream; true when the PS5 should go to rest mode too.</summary>
    public event Action<bool>? DisconnectRequested;

    public bool Visible { get; private set; }

    /// <summary>The open tab, kept while the panel is closed: Picture, Quality or Details.</summary>
    public string Tab { get; set; } = PlayingTabs[0];

    /// <summary>Shows the panel with the running stream's settings as the starting point.</summary>
    public void Open(AppSettings running)
    {
        _quality = running.Quality;
        _hardwareDecoding = running.HardwareDecoding;
        Visible = true;
    }

    public void Close() => Visible = false;

    /// <summary>Draws the panel with its bottom-left corner at <paramref name="bottomLeft"/>.</summary>
    /// <param name="watching">This computer only watches a friend's stream.</param>
    /// <param name="watched">The computer sharing the console watches this stream.</param>
    public void Draw(StreamStatistics? statistics, AppSettings running, Vector2 bottomLeft, bool watching = false, bool watched = false)
    {
        if (!Visible)
            return;

        var viewport = ImGui.GetMainViewport();
        var width = MathF.Min(Theme.Dp(Width), viewport.WorkSize.X - Theme.Dp(32));
        var maxHeight = MathF.Max(Theme.Dp(200), bottomLeft.Y - viewport.WorkPos.Y - Theme.Dp(20));
        ImGui.SetNextWindowPos(bottomLeft, ImGuiCond.Always, new Vector2(0, 1));
        ImGui.SetNextWindowSizeConstraints(new Vector2(width, 0), new Vector2(width, maxHeight));
        ImGui.PushStyleColor(ImGuiCol.WindowBg, Theme.WithAlpha(Theme.Background, 0.96f));
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Theme.Dp(24, Padding));
        ImGui.Begin(
            "stream-settings",
            ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoCollapse
            | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.AlwaysAutoResize);
        ImGui.PopStyleVar();
        ImGui.PopStyleColor();

        DrawHeader(statistics, watched);
        Widgets.Space(6);

        var tabs = watching ? WatchingTabs : PlayingTabs;
        var tab = Math.Max(0, Array.IndexOf(tabs, Tab));
        Widgets.Tabs("tabs", tabs, ref tab);
        Tab = tabs[tab];
        Widgets.Space(6);

        // Only the tab's content scrolls when the window is short, so the header and the buttons stay in view.
        var contentHeight = MathF.Max(Theme.Dp(120), maxHeight - ImGui.GetCursorPosY() - ImGui.GetStyle().ItemSpacing.Y - _footerHeight);
        ImGui.SetNextWindowSizeConstraints(Vector2.Zero, new Vector2(float.MaxValue, contentHeight));
        ImGui.BeginChild("tab", Vector2.Zero, ImGuiChildFlags.AutoResizeY, ImGuiWindowFlags.NoBackground);
        // Tighter than the launcher, so everything fits above the toolbar in a small window.
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, Theme.Dp(12, 8));
        switch (Tab)
        {
            case "Quality":
                DrawQuality();
                break;
            case "Details":
                DrawDetails(statistics, running, watching);
                break;
            default:
                DrawPicture();
                break;
        }

        ImGui.PopStyleVar();
        ImGui.EndChild();

        var footerTop = ImGui.GetCursorPosY();
        Widgets.Space(2);
        DrawFooter(running, watching);
        // The cursor already moved past the item spacing under the buttons, so that stands in for part of the padding.
        _footerHeight = ImGui.GetCursorPosY() - footerTop - ImGui.GetStyle().ItemSpacing.Y + Theme.Dp(Padding);

        if (ImGui.IsWindowFocused(ImGuiFocusedFlags.RootAndChildWindows) && !ImGui.IsAnyItemActive() && ImGui.IsKeyPressed(ImGuiKey.Escape, false))
            Visible = false;
        ImGui.End();
    }

    /// <summary>The title with the close button, and a line that sums up how the stream is doing.</summary>
    private void DrawHeader(StreamStatistics? statistics, bool watched)
    {
        const float close = 36;
        var y = ImGui.GetCursorPosY();
        Widgets.Heading("Stream settings");
        Widgets.SameLineRight(Theme.Dp(close));
        ImGui.SetCursorPosY(y - Theme.Dp(6));
        if (Widgets.IconButton(Icons.X, "close", "Close (F1 or Esc)", close))
            Visible = false;
        ImGui.SetCursorPosY(y + Theme.Dp(30));

        Widgets.Text(Summarize(statistics), Theme.SmallSize, Theme.TextMuted);
        if (watched)
            Widgets.Text($"{Icons.Eye}  The computer sharing this console is watching.", Theme.SmallSize, Theme.Accent);
    }

    private static string Summarize(StreamStatistics? statistics)
    {
        if (statistics is null)
            return "Measuring...";
        var fps = statistics.SmoothMotion == SmoothMotionState.Active
            ? $"{statistics.Fps:0} fps, {statistics.ShownFps:0} shown"
            : $"{statistics.Fps:0} fps";
        var latency = statistics.RttMs is { } rtt ? $"  ·  {rtt} ms" : "";
        return $"{statistics.Width} x {statistics.Height}  ·  {fps}  ·  {statistics.VideoMbps:0.0} Mbps{latency}";
    }

    private void DrawPicture()
    {
        if (PictureEditor.Draw(_settings.Current, descriptions: false) is { } picture)
            _settings.Save(picture);
    }

    private void DrawQuality()
    {
        QualityEditor.Draw(ref _quality);
        Widgets.Space(4);
        Widgets.Toggle("Hardware decoding", "Uses your graphics card to decode the video.", ref _hardwareDecoding);
        Widgets.Text("Applying restarts the stream (about 10 seconds).", Theme.SmallSize, Theme.TextFaint);
    }

    /// <summary>Disconnect on the left; on the quality tab, the buttons that apply or undo its changes on the right.</summary>
    private void DrawFooter(AppSettings running, bool watching)
    {
        if (Widgets.Button(watching ? $"{Icons.X}  Stop watching" : $"{Icons.X}  Disconnect", ButtonKind.Danger))
        {
            if (watching)
                DisconnectRequested?.Invoke(false);
            else
                ImGui.OpenPopup(DisconnectMenu);
        }

        DrawDisconnectMenu();
        if (Tab != "Quality")
            return;

        const string apply = $"{Icons.RotateCw}  Apply and restart";
        const string undo = "Undo";
        var changed = _quality != running.Quality || _hardwareDecoding != running.HardwareDecoding;
        var width = Widgets.ButtonWidth(apply) + (changed ? Widgets.ButtonWidth(undo) + ImGui.GetStyle().ItemSpacing.X : 0);
        Widgets.SameLineRight(width);
        if (changed)
        {
            if (Widgets.Button(undo))
            {
                _quality = running.Quality;
                _hardwareDecoding = running.HardwareDecoding;
            }

            ImGui.SameLine();
        }

        if (Widgets.Button(apply, ButtonKind.Primary, enabled: changed))
        {
            _settings.Save(_settings.Current with { Quality = _quality, HardwareDecoding = _hardwareDecoding });
            Visible = false;
            RestartRequested?.Invoke();
        }
    }

    private void DrawDisconnectMenu()
    {
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Theme.Dp(8, 8));
        if (ImGui.BeginPopup(DisconnectMenu))
        {
            if (ImGui.Selectable($"{Icons.X}  Disconnect"))
                DisconnectRequested?.Invoke(false);
            if (ImGui.Selectable($"{Icons.Power}  Disconnect and put the PS5 in rest mode"))
                DisconnectRequested?.Invoke(true);
            ImGui.EndPopup();
        }

        ImGui.PopStyleVar();
    }

    private static void DrawDetails(StreamStatistics? statistics, AppSettings running, bool watching)
    {
        if (statistics is null)
        {
            Widgets.Progress("Measuring...");
        }
        else
        {
            Stat("Picture", $"{statistics.Width} x {statistics.Height}  ·  {statistics.Fps:0} fps");
            Stat("Bandwidth", $"{statistics.VideoMbps:0.0} Mbps");
            if (statistics.RttMs is { } rtt)
                Stat("Latency", $"{rtt} ms");
            Stat("Decoder", statistics.Decoder ?? "-");
            if (DescribeSmoothMotion(statistics) is { } smoothMotion)
                Stat("Smooth motion", smoothMotion);
            if (statistics.PacketLossPercent is { } loss)
                Stat("Packet loss", $"{loss:0.#} %");
            Stat("Recovered frames", statistics.FecRecoveries.ToString(CultureInfo.InvariantCulture));
            Stat("Lost frames", statistics.FramesLost.ToString(CultureInfo.InvariantCulture));
        }

        Widgets.Space(4);
        if (watching)
            Widgets.Text("Your friend chooses the quality on their computer.", Theme.SmallSize, Theme.TextMuted);
        else
            Stat("Requested", QualityEditor.Describe(running.Quality));
    }

    private static string? DescribeSmoothMotion(StreamStatistics statistics) => statistics.SmoothMotion switch
    {
        SmoothMotionState.Active => $"{statistics.ShownFps:0} fps shown",
        SmoothMotionState.StandingBy => "Standing by (stream is fast enough)",
        SmoothMotionState.Unavailable => "Not available on this computer",
        _ => null,
    };

    private static void Stat(string label, string value)
    {
        Widgets.Text(label, Theme.SmallSize, Theme.TextMuted);
        ImGui.SameLine(Theme.Dp(170));
        Widgets.Text(value, Theme.SmallSize, bold: true);
    }
}
