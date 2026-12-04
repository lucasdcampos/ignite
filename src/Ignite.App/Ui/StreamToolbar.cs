using System.Globalization;
using System.Numerics;
using Hexa.NET.ImGui;
using Ignite.App.Streaming;

namespace Ignite.App.Ui;

internal enum ToolbarAction
{
    None,
    Fullscreen,
    PsButton,
    Settings,
    Details,
    Disconnect,
    DisconnectAndRest,
}

/// <param name="Playing">False while watching a friend's stream: no PS button, and disconnecting needs no choice.</param>
/// <param name="Left">Left edge, in pixels, of the area the toolbar is centered in.</param>
/// <param name="Right">Right edge, in pixels, of that area.</param>
internal readonly record struct ToolbarState(bool Fullscreen, bool Playing, bool SettingsOpen, StreamStatistics? Statistics, float Left, float Right);

/// <summary>
/// The stream controls: a dark pill floating at the bottom with the volume, the PS button, the
/// connection, settings, fullscreen and disconnect. Every color goes through GetColorU32 so the
/// whole bar fades with the style's alpha.
/// </summary>
internal sealed class StreamToolbar
{
    private const float Height = 52;
    private const float Margin = 20;
    private const float Padding = 8;
    private const float ButtonSize = 36;
    private const float SliderWidth = 104;
    private const float SeparatorWidth = 13;
    private const int WheelStep = 5;

    /// <summary>Height of the band along the bottom of the window that the toolbar covers, in design units.</summary>
    public const float Clearance = Height + (Margin * 2);

    /// <summary>Volume from 0 to 100.</summary>
    public int Volume { get; set; } = 100;

    public bool Muted { get; set; }

    /// <summary>True for the frame in which a volume change ended (slider released, wheel turned or mute toggled), so it can be saved.</summary>
    public bool VolumeCommitted { get; private set; }

    /// <summary>The mouse is on the toolbar, a control is held or the menu is open: the toolbar should stay.</summary>
    public bool Engaged { get; private set; }

    public static string DescribeQuality(ConnectionQuality quality) => quality switch
    {
        ConnectionQuality.Good => "Good connection",
        ConnectionQuality.Fair => "Fair connection",
        ConnectionQuality.Poor => "Poor connection",
        _ => "Measuring the connection...",
    };

    /// <summary>
    /// Draws the toolbar. Its window never takes keyboard or gamepad focus, so clicking it leaves
    /// the controller with the game.
    /// </summary>
    public ToolbarAction Draw(in ToolbarState state, float opacity)
    {
        VolumeCommitted = false;
        var viewport = ImGui.GetMainViewport();
        var chip = ChipWidth(state.Statistics);
        var size = new Vector2(Width(state.Playing, chip), Theme.Dp(Height));
        var center = (state.Left + state.Right) / 2;
        var minX = viewport.WorkPos.X + Theme.Dp(8);
        var maxX = MathF.Max(minX, viewport.WorkPos.X + viewport.WorkSize.X - size.X - Theme.Dp(8));
        var position = new Vector2(Math.Clamp(center - (size.X / 2), minX, maxX), viewport.WorkPos.Y + viewport.WorkSize.Y - Theme.Dp(Margin) - size.Y);

        ImGui.PushStyleVar(ImGuiStyleVar.Alpha, opacity);
        ImGui.SetNextWindowPos(position);
        ImGui.SetNextWindowSize(size);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowMinSize, Vector2.One);
        ImGui.Begin(
            "stream-toolbar",
            ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoBackground
            | ImGuiWindowFlags.NoNav | ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoScrollWithMouse);
        ImGui.PopStyleVar(2);

        var drawList = ImGui.GetWindowDrawList();
        drawList.AddRectFilled(position, position + size, ImGui.GetColorU32(Theme.Overlay), size.Y / 2);
        drawList.AddRect(position, position + size, ImGui.GetColorU32(Theme.WithAlpha(Theme.Text, 0.08f)), size.Y / 2, ImDrawFlags.None, Theme.Dp(1));

        var action = ToolbarAction.None;
        var button = Theme.Dp(ButtonSize);
        var y = position.Y + ((size.Y - button) / 2);
        var x = position.X + Theme.Dp(Padding);
        if (RoundButton("mute", VolumeIcon, Muted ? "Unmute" : "Mute", new Vector2(x, y)))
            ToggleMute();
        x += button;
        VolumeSlider(new Vector2(x, y), Theme.Dp(SliderWidth));
        x = Separator(drawList, x + Theme.Dp(SliderWidth), position.Y, size.Y);

        if (state.Playing)
        {
            if (PsButton(new Vector2(x, y)))
                action = ToolbarAction.PsButton;
            x = Separator(drawList, x + button, position.Y, size.Y);
        }

        if (ConnectionChip(new Vector2(x, y), chip, state.Statistics))
            action = ToolbarAction.Details;
        x += chip;
        if (RoundButton("settings", Icons.Settings, "Stream settings (F1)", new Vector2(x, y), state.SettingsOpen))
            action = ToolbarAction.Settings;
        x += button;
        if (RoundButton("fullscreen", state.Fullscreen ? Icons.Minimize : Icons.Maximize, state.Fullscreen ? "Exit fullscreen (F11)" : "Fullscreen (F11)", new Vector2(x, y)))
            action = ToolbarAction.Fullscreen;
        x = Separator(drawList, x + button, position.Y, size.Y);

        if (RoundButton("disconnect", Icons.LogOut, state.Playing ? "Disconnect" : "Stop watching", new Vector2(x, y)))
        {
            if (state.Playing)
                ImGui.OpenPopup(DisconnectMenu.Id);
            else
                action = ToolbarAction.Disconnect;
        }

        var rest = DisconnectMenu.Draw(new Vector2(x + button, position.Y - Theme.Dp(8)), new Vector2(1, 1));
        if (rest is { } toRest)
            action = toRest ? ToolbarAction.DisconnectAndRest : ToolbarAction.Disconnect;

        Engaged = ImGui.IsWindowHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem | ImGuiHoveredFlags.AllowWhenBlockedByPopup)
            || ImGui.IsPopupOpen(DisconnectMenu.Id)
            || ImGui.IsAnyItemActive();
        ImGui.End();
        ImGui.PopStyleVar();
        return action;
    }

    private string VolumeIcon => Muted || Volume == 0 ? Icons.VolumeX : Volume < 50 ? Icons.Volume1 : Icons.Volume2;

    private static float Width(bool playing, float chip)
    {
        var button = ButtonSize;
        var units = (Padding * 2) + button + SliderWidth + SeparatorWidth + (playing ? button + SeparatorWidth : 0) + (button * 2) + SeparatorWidth + button;
        return Theme.Dp(units) + chip;
    }

    private void ToggleMute()
    {
        if (Muted || Volume == 0)
        {
            Muted = false;
            if (Volume == 0)
                Volume = 50;
        }
        else
        {
            Muted = true;
        }

        VolumeCommitted = true;
    }

    /// <summary>Dragging sets the volume, the wheel steps it, and while it changes its value shows above.</summary>
    private void VolumeSlider(Vector2 position, float width)
    {
        var height = Theme.Dp(ButtonSize);
        ImGui.SetCursorScreenPos(position);
        ImGui.InvisibleButton("volume", new Vector2(width, height));
        var hovered = ImGui.IsItemHovered();
        var active = ImGui.IsItemActive();
        var left = position.X + Theme.Dp(8);
        var right = position.X + width - Theme.Dp(10);
        if (active)
        {
            Volume = (int)MathF.Round(Math.Clamp((ImGui.GetIO().MousePos.X - left) / (right - left), 0, 1) * 100);
            Muted = false;
        }

        if (ImGui.IsItemDeactivated())
            VolumeCommitted = true;
        var wheel = hovered ? ImGui.GetIO().MouseWheel : 0;
        if (wheel != 0)
        {
            Volume = Math.Clamp(Volume + (wheel > 0 ? WheelStep : -WheelStep), 0, 100);
            Muted = false;
            VolumeCommitted = true;
        }

        var drawList = ImGui.GetWindowDrawList();
        var middle = position.Y + (height / 2);
        var track = Theme.Dp(4);
        var level = Muted ? 0 : Volume / 100f;
        var knob = left + ((right - left) * level);
        if (active || wheel != 0)
            Tooltip(Volume.ToString(CultureInfo.InvariantCulture) + "%", knob, immediately: true);
        else
            Tooltip("Volume", position.X + (width / 2));

        drawList.AddRectFilled(new Vector2(left, middle - (track / 2)), new Vector2(right, middle + (track / 2)), ImGui.GetColorU32(Theme.WithAlpha(Theme.Text, 0.22f)), track / 2);
        if (level > 0)
            drawList.AddRectFilled(new Vector2(left, middle - (track / 2)), new Vector2(knob, middle + (track / 2)), ImGui.GetColorU32(Theme.Text), track / 2);
        drawList.AddCircleFilled(new Vector2(knob, middle), Theme.Dp(hovered || active ? 7 : 6), ImGui.GetColorU32(Theme.Text), 24);
    }

    /// <summary>A tooltip for the last item, centered above the bar at <paramref name="x"/>.</summary>
    /// <param name="immediately">Shows it without the usual hover delay, while a control is being changed.</param>
    private static void Tooltip(string text, float x, bool immediately = false)
    {
        if (!immediately && !ImGui.IsItemHovered(ImGuiHoveredFlags.ForTooltip))
            return;
        PlaceTooltip(x);
        ImGui.BeginTooltip();
        // Wrapped text would shrink an auto-sized tooltip to one character per line.
        Widgets.Text(text, Theme.SmallSize, wrap: false);
        ImGui.EndTooltip();
    }

    private static void PlaceTooltip(float x) =>
        ImGui.SetNextWindowPos(new Vector2(x, ImGui.GetWindowPos().Y - Theme.Dp(10)), ImGuiCond.Always, new Vector2(0.5f, 1));

    private static float Separator(ImDrawListPtr drawList, float x, float top, float height)
    {
        var lineX = MathF.Round(x + Theme.Dp(SeparatorWidth / 2));
        drawList.AddRectFilled(new Vector2(lineX, top + Theme.Dp(16)), new Vector2(lineX + MathF.Max(1, MathF.Round(Theme.Dp(1))), top + height - Theme.Dp(16)), ImGui.GetColorU32(Theme.WithAlpha(Theme.Text, 0.12f)));
        return x + Theme.Dp(SeparatorWidth);
    }

    /// <summary>A transparent round button that lights up under the mouse, or stays lit while <paramref name="active"/>.</summary>
    private static bool RoundButton(string id, string icon, string tooltip, Vector2 position, bool active = false)
    {
        var size = Theme.Dp(ButtonSize);
        ImGui.SetCursorScreenPos(position);
        var clicked = ImGui.InvisibleButton(id, new Vector2(size));
        var hovered = ImGui.IsItemHovered();
        var held = ImGui.IsItemActive();
        var center = position + new Vector2(size / 2);
        Tooltip(tooltip, center.X);
        var drawList = ImGui.GetWindowDrawList();
        var fill = held ? 0.18f : hovered || active ? 0.12f : 0;
        if (fill > 0)
            drawList.AddCircleFilled(center, size / 2, ImGui.GetColorU32(Theme.WithAlpha(Theme.Text, fill)), 32);
        Widgets.DrawCentered(drawList, Theme.Regular, 18, center, ImGui.GetColorU32(Theme.WithAlpha(Theme.Text, hovered || active ? 1 : 0.85f)), icon);
        return clicked;
    }

    /// <summary>A small white disc with "PS", like the controller's button.</summary>
    private static bool PsButton(Vector2 position)
    {
        var size = Theme.Dp(ButtonSize);
        ImGui.SetCursorScreenPos(position);
        var clicked = ImGui.InvisibleButton("ps", new Vector2(size));
        var hovered = ImGui.IsItemHovered();
        var held = ImGui.IsItemActive();
        var center = position + new Vector2(size / 2);
        Tooltip("PS button", center.X);
        var drawList = ImGui.GetWindowDrawList();
        var fill = held ? Theme.AccentActive : hovered ? Theme.AccentHover : Theme.Accent;
        drawList.AddCircleFilled(center, Theme.Dp(hovered ? 15 : 14), ImGui.GetColorU32(fill), 32);
        Widgets.DrawCentered(drawList, Theme.SemiBold, 12, center, ImGui.GetColorU32(Theme.OnAccent), "PS");
        return clicked;
    }

    private static float ChipWidth(StreamStatistics? statistics)
    {
        ImGui.PushFont(Theme.SemiBold, Theme.CaptionSize);
        var text = ImGui.CalcTextSize(ChipLabel(statistics)).X;
        ImGui.PopFont();
        return Theme.Dp(12 + 13 + 7 + 12) + text;
    }

    private static string ChipLabel(StreamStatistics? statistics) => statistics switch
    {
        { RttMs: { } rtt } => $"{rtt} ms",
        { Fps: > 0 and var fps } => $"{fps:0} fps",
        _ => "...",
    };

    /// <summary>Signal bars in the connection's color and the latency; the tooltip sums up the stream.</summary>
    private static unsafe bool ConnectionChip(Vector2 position, float width, StreamStatistics? statistics)
    {
        var height = Theme.Dp(ButtonSize);
        ImGui.SetCursorScreenPos(position);
        var clicked = ImGui.InvisibleButton("connection", new Vector2(width, height));
        var hovered = ImGui.IsItemHovered();
        var drawList = ImGui.GetWindowDrawList();
        if (hovered)
            drawList.AddRectFilled(position, position + new Vector2(width, height), ImGui.GetColorU32(Theme.WithAlpha(Theme.Text, 0.12f)), height / 2);

        var quality = statistics?.Quality ?? ConnectionQuality.Unknown;
        var (lit, color) = quality switch
        {
            ConnectionQuality.Good => (3, Theme.Success),
            ConnectionQuality.Fair => (2, Theme.Warning),
            ConnectionQuality.Poor => (1, Theme.Danger),
            _ => (0, Theme.Text),
        };
        var bottom = position.Y + (height / 2) + Theme.Dp(6);
        for (var i = 0; i < 3; i++)
        {
            var left = position.X + Theme.Dp(12 + (i * 5));
            var top = bottom - Theme.Dp(5 + (i * 3.5f));
            var barColor = i < lit ? color : Theme.WithAlpha(Theme.Text, 0.25f);
            drawList.AddRectFilled(new Vector2(left, top), new Vector2(left + Theme.Dp(3), bottom), ImGui.GetColorU32(barColor), Theme.Dp(1));
        }

        var label = ChipLabel(statistics);
        ImGui.PushFont(Theme.SemiBold, Theme.CaptionSize);
        var textHeight = ImGui.CalcTextSize(label).Y;
        ImGui.PopFont();
        drawList.AddText(Theme.SemiBold.Handle, Theme.Dp(Theme.CaptionSize), new Vector2(position.X + Theme.Dp(12 + 13 + 7), position.Y + ((height - textHeight) / 2)), ImGui.GetColorU32(Theme.WithAlpha(Theme.Text, 0.85f)), label);

        if (ImGui.IsItemHovered(ImGuiHoveredFlags.ForTooltip))
        {
            PlaceTooltip(position.X + (width / 2));
            ImGui.BeginTooltip();
            DrawSummary(statistics);
            ImGui.EndTooltip();
        }

        return clicked;
    }

    private static void DrawSummary(StreamStatistics? statistics)
    {
        if (statistics is null)
        {
            Widgets.Text("Measuring the connection...", Theme.SmallSize, wrap: false);
            return;
        }

        if (statistics.Quality != ConnectionQuality.Unknown)
            Widgets.Text(DescribeQuality(statistics.Quality), Theme.SmallSize, bold: true, wrap: false);
        Widgets.Text($"{statistics.Width} × {statistics.Height}  ·  {statistics.Fps:0} fps  ·  {statistics.VideoMbps:0.0} Mbps", Theme.SmallSize, Theme.TextMuted, wrap: false);
        if (statistics.RttMs is { } rtt)
            Widgets.Text($"{rtt} ms latency" + (statistics.PacketLossPercent is { } loss ? $"  ·  {loss:0.#} % packet loss" : ""), Theme.SmallSize, Theme.TextMuted, wrap: false);
        Widgets.Text("Click for details", Theme.SmallSize, Theme.TextFaint, wrap: false);
    }
}
