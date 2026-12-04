using System.Globalization;
using System.Numerics;
using Hexa.NET.ImGui;
using Ignite.App.Streaming;
using Ignite.App.Video;
using Ignite.Core.Settings;

namespace Ignite.App.Ui;

/// <summary>
/// The stream's settings in a sheet along the right edge: how the stream is doing, then tabs.
/// Picture settings apply at once; quality settings are fixed for a session, so applying them
/// restarts the stream (docs/protocol/09-stream-connection.md#changing-the-quality). A watched
/// stream has no quality settings: the friend who plays chose them.
/// </summary>
internal sealed class StreamPanel
{
    public const string PictureTab = "Picture";
    public const string QualityTab = "Quality";
    public const string DetailsTab = "Details";

    private const float Width = 380;
    private const float Margin = 12;
    private const double SlideSeconds = 0.18;
    private static readonly string[] PlayingTabs = [PictureTab, QualityTab, DetailsTab];
    private static readonly string[] WatchingTabs = [PictureTab, DetailsTab];
    private static readonly Vector4 Background = Theme.WithAlpha(Theme.Surface, 0.96f);

    private readonly SettingsStore _settings;
    private StreamQuality _quality = new();
    private bool _customQuality;
    private bool _hardwareDecoding;
    private double _openedAt = double.NegativeInfinity;

    public StreamPanel(SettingsStore settings) => _settings = settings;

    public event Action? RestartRequested;

    /// <summary>The user ends the stream; true when the PS5 should go to rest mode too.</summary>
    public event Action<bool>? DisconnectRequested;

    public bool Visible { get; private set; }

    /// <summary>The open tab, kept while the panel is closed.</summary>
    public string Tab { get; set; } = PictureTab;

    /// <summary>Where the panel's left edge is while it is open, in pixels, so the toolbar can stay beside it.</summary>
    public static float Left
    {
        get
        {
            var viewport = ImGui.GetMainViewport();
            return viewport.WorkPos.X + viewport.WorkSize.X - Theme.Dp(Margin) - PanelWidth(viewport);
        }
    }

    /// <summary>Shows the panel with the running stream's settings as the starting point.</summary>
    /// <param name="tab">The tab to show, or null for the one last open.</param>
    public void Open(AppSettings running, string? tab = null)
    {
        _quality = running.Quality;
        _customQuality = QualityPresets.Match(_quality) is null;
        _hardwareDecoding = running.HardwareDecoding;
        if (tab is not null)
            Tab = tab;
        if (!Visible)
            _openedAt = ImGui.GetTime();
        Visible = true;
    }

    public void Close() => Visible = false;

    /// <param name="watching">This computer only watches a friend's stream.</param>
    /// <param name="watched">The computer sharing the console watches this stream.</param>
    public void Draw(StreamStatistics? statistics, AppSettings running, string consoleName, bool watching = false, bool watched = false)
    {
        if (!Visible)
            return;

        // Slides in from the right while it fades in.
        var progress = (float)Math.Clamp((ImGui.GetTime() - _openedAt) / SlideSeconds, 0, 1);
        var eased = 1 - MathF.Pow(1 - progress, 3);
        var viewport = ImGui.GetMainViewport();
        var size = new Vector2(PanelWidth(viewport), viewport.WorkSize.Y - Theme.Dp(Margin * 2));
        ImGui.SetNextWindowPos(new Vector2(Left + ((1 - eased) * Theme.Dp(24)), viewport.WorkPos.Y + Theme.Dp(Margin)));
        ImGui.SetNextWindowSize(size);
        ImGui.PushStyleVar(ImGuiStyleVar.Alpha, eased);
        ImGui.PushStyleColor(ImGuiCol.WindowBg, Background);
        ImGui.PushStyleColor(ImGuiCol.Border, Theme.WithAlpha(Theme.Text, 0.08f));
        ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, Theme.Dp(1));
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Theme.Dp(20, 18));
        ImGui.Begin(
            "stream-settings",
            ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoCollapse
            | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse);
        ImGui.PopStyleVar(2);
        ImGui.PopStyleColor(2);

        DrawHeader(statistics, consoleName, watching, watched);
        Widgets.Space(12);
        DrawStats(statistics);
        Widgets.Space(14);

        var tabs = watching ? WatchingTabs : PlayingTabs;
        var tab = Math.Max(0, Array.IndexOf(tabs, Tab));
        Widgets.Segmented("tabs", tabs, ref tab);
        Tab = tabs[tab];
        Widgets.Space(6);

        // Only the tab scrolls, so the header, the tabs and the buttons stay in view.
        var footer = Theme.Dp(12) + Widgets.ButtonHeight(small: true);
        var contentHeight = MathF.Max(Theme.Dp(80), ImGui.GetContentRegionAvail().Y - footer - ImGui.GetStyle().ItemSpacing.Y);
        ImGui.BeginChild("tab", new Vector2(0, contentHeight), ImGuiChildFlags.None, ImGuiWindowFlags.NoBackground);
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, Theme.Dp(12, 10));
        Widgets.Space(4);
        switch (Tab)
        {
            case QualityTab:
                DrawQuality();
                break;
            case DetailsTab:
                DrawDetails(statistics, running, watching);
                break;
            default:
                DrawPicture();
                break;
        }

        ImGui.PopStyleVar();
        ImGui.EndChild();

        Widgets.Space(4);
        DrawFooter(running, watching);

        if (ImGui.IsWindowFocused(ImGuiFocusedFlags.RootAndChildWindows) && !ImGui.IsAnyItemActive() && ImGui.IsKeyPressed(ImGuiKey.Escape, false))
            Visible = false;
        ImGui.End();
        ImGui.PopStyleVar();
    }

    private static float PanelWidth(ImGuiViewportPtr viewport) => MathF.Min(Theme.Dp(Width), viewport.WorkSize.X - Theme.Dp(Margin * 2));

    /// <summary>The console's name with the close button, and how the connection is doing.</summary>
    private void DrawHeader(StreamStatistics? statistics, string consoleName, bool watching, bool watched)
    {
        const float close = 32;
        var y = ImGui.GetCursorPosY();
        ImGui.PushFont(Theme.SemiBold, Theme.HeadingSize - 2);
        var name = Widgets.Ellipsize(consoleName, ImGui.GetContentRegionAvail().X - Theme.Dp(close + 12));
        ImGui.PopFont();
        Widgets.Text(name, Theme.HeadingSize - 2, bold: true);
        Widgets.SameLineRight(Theme.Dp(close));
        ImGui.SetCursorPosY(y - Theme.Dp(5));
        if (Widgets.IconButton(Icons.X, "close", "Close (F1 or Esc)", close))
            Visible = false;
        ImGui.SetCursorPosY(y + Theme.Dp(26));

        if (watching)
        {
            Widgets.Text($"{Icons.Eye}  Watching your friend's stream", Theme.SmallSize, Theme.TextMuted);
            return;
        }

        var quality = statistics?.Quality ?? ConnectionQuality.Unknown;
        Widgets.Dot(quality switch
        {
            ConnectionQuality.Good => Theme.Success,
            ConnectionQuality.Fair => Theme.Warning,
            ConnectionQuality.Poor => Theme.Danger,
            _ => Theme.TextFaint,
        });
        ImGui.SameLine(0, Theme.Dp(8));
        Widgets.Text(StreamToolbar.DescribeQuality(quality), Theme.SmallSize, Theme.TextMuted);
        if (watched)
            Widgets.Text($"{Icons.Eye}  The computer sharing this console is watching.", Theme.SmallSize, Theme.TextMuted);
    }

    /// <summary>Four figures side by side: resolution, frame rate, bitrate and latency.</summary>
    private static unsafe void DrawStats(StreamStatistics? statistics)
    {
        var figures = new (string Value, string Label)[]
        {
            (statistics is { Height: > 0 } ? $"{statistics.Height}p" : "-", "Resolution"),
            (statistics is null ? "-" : $"{statistics.Fps:0} fps", "Frame rate"),
            (statistics is null ? "-" : $"{statistics.VideoMbps:0.0} Mbps", "Bitrate"),
            (statistics?.RttMs is { } rtt ? $"{rtt} ms" : "-", "Latency"),
        };
        var start = ImGui.GetCursorScreenPos();
        var size = new Vector2(ImGui.GetContentRegionAvail().X, Theme.Dp(58));
        var drawList = ImGui.GetWindowDrawList();
        drawList.AddRectFilled(start, start + size, ImGui.GetColorU32(Theme.WithAlpha(Theme.Background, 0.9f)), Theme.Dp(12));
        drawList.AddRect(start, start + size, ImGui.GetColorU32(Theme.Border), Theme.Dp(12), ImDrawFlags.None, Theme.Dp(1));
        var column = size.X / figures.Length;
        for (var i = 0; i < figures.Length; i++)
        {
            var center = start.X + (column * (i + 0.5f));
            if (i > 0)
            {
                var x = MathF.Round(start.X + (column * i));
                drawList.AddRectFilled(new Vector2(x, start.Y + Theme.Dp(14)), new Vector2(x + MathF.Max(1, MathF.Round(Theme.Dp(1))), start.Y + size.Y - Theme.Dp(14)), ImGui.GetColorU32(Theme.Border));
            }

            Widgets.DrawCentered(drawList, Theme.SemiBold, Theme.SmallSize + 1, new Vector2(center, start.Y + Theme.Dp(22)), ImGui.GetColorU32(Theme.Text), figures[i].Value);
            Widgets.DrawCentered(drawList, Theme.Regular, Theme.CaptionSize - 1, new Vector2(center, start.Y + Theme.Dp(40)), ImGui.GetColorU32(Theme.TextFaint), figures[i].Label);
        }

        ImGui.Dummy(size);
    }

    private void DrawPicture()
    {
        if (PictureEditor.Draw(_settings.Current, compact: true) is { } picture)
            _settings.Save(picture);
    }

    private void DrawQuality()
    {
        if (QualityPicker.Draw(_quality, ref _customQuality) is { } preset)
            _quality = preset.ToQuality();
        if (_customQuality)
        {
            Widgets.Space(4);
            QualityEditor.Draw(ref _quality);
        }

        Widgets.Divider();
        Widgets.Toggle("Hardware decoding", "Uses your graphics card to decode the video.", ref _hardwareDecoding);
        Widgets.Space(2);
        Widgets.Text("Applying a new quality restarts the stream, which takes about 10 seconds.", Theme.SmallSize, Theme.TextFaint);
    }

    /// <summary>Disconnect on the left; on the quality tab, the buttons that apply or undo its changes on the right.</summary>
    private void DrawFooter(AppSettings running, bool watching)
    {
        var disconnect = watching ? $"{Icons.LogOut}  Stop watching" : $"{Icons.LogOut}  Disconnect";
        var position = ImGui.GetCursorScreenPos();
        if (Widgets.Button(disconnect, ButtonKind.Danger, small: true))
        {
            if (watching)
                DisconnectRequested?.Invoke(false);
            else
                ImGui.OpenPopup(DisconnectMenu.Id);
        }

        if (DisconnectMenu.Draw(position - Theme.Dp(0, 8), new Vector2(0, 1)) is { } rest)
            DisconnectRequested?.Invoke(rest);
        if (Tab != QualityTab || watching)
            return;

        const string apply = "Restart to apply";
        const string undo = "Undo";
        var changed = _quality != running.Quality || _hardwareDecoding != running.HardwareDecoding;
        var width = Widgets.ButtonWidth(apply, small: true) + (changed ? Widgets.ButtonWidth(undo, small: true) + Theme.Dp(6) : 0);
        Widgets.SameLineRight(width);
        if (changed)
        {
            if (Widgets.Button(undo, ButtonKind.Ghost, small: true))
            {
                _quality = running.Quality;
                _customQuality = QualityPresets.Match(_quality) is null;
                _hardwareDecoding = running.HardwareDecoding;
            }

            ImGui.SameLine(0, Theme.Dp(6));
        }

        if (Widgets.Button(apply, ButtonKind.Primary, enabled: changed, small: true))
        {
            _settings.Save(_settings.Current with { Quality = _quality, HardwareDecoding = _hardwareDecoding });
            Visible = false;
            RestartRequested?.Invoke();
        }
    }

    private static void DrawDetails(StreamStatistics? statistics, AppSettings running, bool watching)
    {
        if (statistics is null)
        {
            Widgets.Progress("Measuring...", Theme.SmallSize);
        }
        else
        {
            Detail("Picture", $"{statistics.Width} × {statistics.Height}");
            Detail("Frame rate", statistics.SmoothMotion == SmoothMotionState.Active ? $"{statistics.Fps:0} fps, {statistics.ShownFps:0} shown" : $"{statistics.Fps:0} fps");
            Detail("Bitrate", $"{statistics.VideoMbps:0.0} Mbps");
            if (statistics.RttMs is { } rtt)
                Detail("Latency", $"{rtt} ms");
            if (statistics.PacketLossPercent is { } loss)
                Detail("Packet loss", $"{loss:0.#} %");
            Detail("Decoder", statistics.Decoder ?? "-");
            if (DescribeSmoothMotion(statistics) is { } smoothMotion)
                Detail("Smooth motion", smoothMotion);
            Detail("Recovered frames", statistics.FecRecoveries.ToString(CultureInfo.InvariantCulture));
            Detail("Lost frames", statistics.FramesLost.ToString(CultureInfo.InvariantCulture));
        }

        Widgets.Divider();
        if (watching)
            Widgets.Text("Your friend chooses the quality on their computer.", Theme.SmallSize, Theme.TextMuted);
        else
            Detail("Requested", QualityEditor.Describe(running.Quality));
    }

    private static string? DescribeSmoothMotion(StreamStatistics statistics) => statistics.SmoothMotion switch
    {
        SmoothMotionState.Active => $"{statistics.ShownFps:0} fps shown",
        SmoothMotionState.StandingBy => "Standing by (measuring rate or no suitable cadence)",
        SmoothMotionState.Unavailable => "Not available on this computer",
        _ => null,
    };

    /// <summary>A label on the left and its value on the right.</summary>
    private static void Detail(string label, string value)
    {
        Widgets.Text(label, Theme.SmallSize, Theme.TextMuted);
        ImGui.PushFont(Theme.SemiBold, Theme.SmallSize);
        var width = ImGui.CalcTextSize(value).X;
        ImGui.PopFont();
        Widgets.SameLineRight(width);
        Widgets.Text(value, Theme.SmallSize, bold: true);
    }
}
