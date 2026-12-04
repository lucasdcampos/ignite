using System.Globalization;
using System.Numerics;
using System.Text;
using Hexa.NET.ImGui;

namespace Ignite.App.Ui;

internal enum ButtonKind
{
    Primary,
    Secondary,
    Ghost,
    Danger,
}

/// <summary>The launcher's building blocks, drawn on top of Dear ImGui items so keyboard and gamepad navigation keep working.</summary>
internal static class Widgets
{
    /// <summary>Item width that fills the remaining space (ImGui's -FLT_MIN convention).</summary>
    public const float Fill = -1.17549435e-38f;

    public static void Text(string text, float size = Theme.BodySize, Vector4? color = null, bool bold = false, bool wrap = true)
    {
        ImGui.PushFont(bold ? Theme.SemiBold : Theme.Regular, size);
        ImGui.PushStyleColor(ImGuiCol.Text, color ?? Theme.Text);
        if (wrap)
        {
            // TextWrapped takes a printf format, so a lone % would be swallowed.
            ImGui.TextWrapped(text.Contains('%') ? text.Replace("%", "%%") : text);
        }
        else
        {
            ImGui.TextUnformatted(text);
        }
        ImGui.PopStyleColor();
        ImGui.PopFont();
    }

    public static void Title(string text) => Text(text, Theme.TitleSize, bold: true);

    public static void Heading(string text) => Text(text, Theme.HeadingSize, bold: true);

    public static void Muted(string text, float size = Theme.BodySize) => Text(text, size, Theme.TextMuted);

    /// <summary>A small bold caption above a control.</summary>
    public static void Label(string text) => Text(text, Theme.SmallSize, Theme.TextMuted, bold: true);

    /// <summary>A single line of text centered in the available width.</summary>
    public static void Centered(string text, float size = Theme.BodySize, Vector4? color = null, bool bold = false)
    {
        ImGui.PushFont(bold ? Theme.SemiBold : Theme.Regular, size);
        var width = ImGui.CalcTextSize(text).X;
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + MathF.Max(0, (ImGui.GetContentRegionAvail().X - width) / 2));
        ImGui.PushStyleColor(ImGuiCol.Text, color ?? Theme.Text);
        ImGui.TextUnformatted(text);
        ImGui.PopStyleColor();
        ImGui.PopFont();
    }

    /// <summary>Text wrapped between words at <paramref name="maxWidth"/> design units, each line centered.</summary>
    public static void CenteredParagraph(string text, float maxWidth, float size = Theme.BodySize, Vector4? color = null)
    {
        ImGui.PushFont(Theme.Regular, size);
        var wrap = MathF.Min(Theme.Dp(maxWidth), ImGui.GetContentRegionAvail().X);
        var lines = WrapLines(text, wrap);
        ImGui.PopFont();
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(ImGui.GetStyle().ItemSpacing.X, Theme.Dp(3)));
        foreach (var line in lines)
            Centered(line, size, color ?? Theme.TextMuted);
        ImGui.PopStyleVar();
    }

    public static void Space(float height) => ImGui.Dummy(new Vector2(0, Theme.Dp(height)));

    /// <summary>Continues the current line so that an item of <paramref name="width"/> ends at the right edge.</summary>
    public static void SameLineRight(float width)
    {
        ImGui.SameLine();
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X - width);
    }

    /// <summary>Moves the cursor right so that an item of <paramref name="width"/> on a new line ends at the right edge.</summary>
    public static void AlignRight(float width) =>
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + MathF.Max(0, ImGui.GetContentRegionAvail().X - width));

    /// <summary>A text button; <paramref name="small"/> ones sit in rows, notices and headers.</summary>
    public static bool Button(string label, ButtonKind kind = ButtonKind.Secondary, float width = 0, bool enabled = true, bool small = false, float height = 0, float? textSize = null)
    {
        var (normal, hovered, active, text) = kind switch
        {
            ButtonKind.Primary => (Theme.Accent, Theme.AccentHover, Theme.AccentActive, Theme.OnAccent),
            ButtonKind.Ghost => (Theme.WithAlpha(Theme.SurfaceRaised, 0), Theme.SurfaceRaised, Theme.SurfaceRaisedHover, Theme.TextMuted),
            ButtonKind.Danger => (Theme.WithAlpha(Theme.Danger, 0.12f), Theme.WithAlpha(Theme.Danger, 0.2f), Theme.WithAlpha(Theme.Danger, 0.28f), Theme.Danger),
            _ => (Theme.SurfaceRaised, Theme.SurfaceRaisedHover, Theme.SurfaceRaisedActive, Theme.Text),
        };
        ImGui.PushStyleColor(ImGuiCol.Button, normal);
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, hovered);
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, active);
        ImGui.PushStyleColor(ImGuiCol.Text, text);
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, small ? Theme.Dp(12, 9) : Theme.Dp(18, 12));
        ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, Theme.Dp(small ? 8 : 10));
        ImGui.PushFont(Theme.SemiBold, textSize ?? (small ? Theme.SmallSize : Theme.BodySize));
        ImGui.BeginDisabled(!enabled);
        var clicked = ImGui.Button(label, new Vector2(width, height));
        ImGui.EndDisabled();
        ImGui.PopFont();
        ImGui.PopStyleVar(2);
        ImGui.PopStyleColor(4);
        return clicked && enabled;
    }

    /// <summary>The width <see cref="Button"/> needs for a label.</summary>
    public static float ButtonWidth(string label, bool small = false, float? textSize = null)
    {
        ImGui.PushFont(Theme.SemiBold, textSize ?? (small ? Theme.SmallSize : Theme.BodySize));
        var width = ImGui.CalcTextSize(label, true).X;
        ImGui.PopFont();
        return width + Theme.Dp(small ? 24 : 36);
    }

    /// <summary>The default height of a <see cref="Button"/> without a custom height.</summary>
    public static float ButtonHeight(bool small = false) => Theme.Dp(small ? 32 : 40);

    /// <param name="active">Draws the button as pressed, for a toggle or the page that is open.</param>
    public static bool IconButton(string icon, string id, string tooltip, float size = 36, bool active = false)
    {
        var pixels = Theme.Dp(size);
        ImGui.PushStyleColor(ImGuiCol.Button, active ? Theme.SurfaceRaised : Theme.WithAlpha(Theme.SurfaceRaised, 0));
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, active ? Theme.SurfaceRaisedHover : Theme.SurfaceRaised);
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, Theme.SurfaceRaisedHover);
        ImGui.PushStyleColor(ImGuiCol.Text, active ? Theme.Text : Theme.TextMuted);
        ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, pixels / 2);
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, Vector2.Zero);
        ImGui.PushFont(Theme.Regular, size * 0.5f);
        var clicked = ImGui.Button($"{icon}##{id}", new Vector2(pixels, pixels));
        ImGui.PopFont();
        ImGui.PopStyleVar(2);
        ImGui.PopStyleColor(4);
        ImGui.SetItemTooltip(tooltip);
        return clicked;
    }

    public static void Spinner(float radius = 9, Vector4? color = null, float thickness = 2.5f)
    {
        var r = Theme.Dp(radius);
        var width = Theme.Dp(thickness);
        var position = ImGui.GetCursorScreenPos();
        var size = new Vector2((r + width) * 2);
        ImGui.Dummy(size);
        var start = (float)ImGui.GetTime() * 6;
        var drawList = ImGui.GetWindowDrawList();
        drawList.AddCircle(position + size / 2, r, ImGui.GetColorU32(Theme.WithAlpha(color ?? Theme.Accent, 0.15f)), 32, width);
        drawList.PathArcTo(position + size / 2, r, start, start + MathF.PI * 0.6f, 24);
        drawList.PathStroke(ImGui.GetColorU32(color ?? Theme.Accent), ImDrawFlags.None, width);
    }

    /// <summary>A spinner followed by a line of text, vertically aligned.</summary>
    public static void Progress(string text, float size = Theme.BodySize, bool centered = false)
    {
        ImGui.PushFont(Theme.Regular, size);
        var lineHeight = ImGui.GetTextLineHeight();
        var textWidth = ImGui.CalcTextSize(text).X;
        ImGui.PopFont();
        if (centered)
        {
            var width = Theme.Dp(18 + 10) + textWidth;
            ImGui.SetCursorPosX(ImGui.GetCursorPosX() + MathF.Max(0, (ImGui.GetContentRegionAvail().X - width) / 2));
        }

        var y = ImGui.GetCursorPosY();
        Spinner(7, Theme.TextMuted, 2);
        var spinner = ImGui.GetItemRectSize().Y;
        ImGui.SameLine(0, Theme.Dp(10));
        ImGui.SetCursorPosY(y + ((spinner - lineHeight) / 2));
        Text(text, size, Theme.TextMuted);
    }

    public static void Dot(Vector4 color, float radius = 4)
    {
        var height = ImGui.GetTextLineHeight();
        var position = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(Theme.Dp(radius * 2), height));
        ImGui.GetWindowDrawList().AddCircleFilled(position + new Vector2(Theme.Dp(radius), height / 2), Theme.Dp(radius), ImGui.GetColorU32(color));
    }

    /// <summary>A thin line across the available width, between the rows of a section.</summary>
    public static void Divider()
    {
        var position = ImGui.GetCursorScreenPos();
        var width = ImGui.GetContentRegionAvail().X;
        var thickness = MathF.Max(1, MathF.Round(Theme.Dp(1)));
        ImGui.Dummy(new Vector2(width, thickness));
        ImGui.GetWindowDrawList().AddRectFilled(position, position + new Vector2(width, thickness), ImGui.GetColorU32(Theme.Border));
    }

    /// <summary>A slider over the available width with its value written on the right.</summary>
    public static bool Slider(string id, ref float value, float min, float max, string format, string valueText)
    {
        var changed = false;
        var current = value;
        DrawSlider(valueText, () => changed = ImGui.SliderFloat(id, ref current, min, max, format, ImGuiSliderFlags.NoInput), (current - min) / (max - min));
        value = current;
        return changed;
    }

    public static bool Slider(string id, ref int value, int min, int max, string valueText)
    {
        var changed = false;
        var current = value;
        DrawSlider(valueText, () => changed = ImGui.SliderInt(id, ref current, min, max, "%d", ImGuiSliderFlags.NoInput), (current - min) / (float)(max - min));
        value = current;
        return changed;
    }

    /// <summary>
    /// A label, an optional description and a control on the right, centered on each other.
    /// <paramref name="control"/> draws an item <paramref name="controlWidth"/> by
    /// <paramref name="controlHeight"/> pixels wide where the cursor is.
    /// </summary>
    public static bool Row(string label, string? description, float controlWidth, float controlHeight, Func<bool> control)
    {
        var width = ImGui.GetContentRegionAvail().X;
        var start = ImGui.GetCursorPos();
        var gap = Theme.Dp(20);
        var textWidth = MathF.Max(Theme.Dp(80), width - controlWidth - gap);
        var textHeight = RowTextHeight(label, description, textWidth);
        var height = MathF.Max(textHeight, controlHeight);

        ImGui.SetCursorPos(start + new Vector2(0, (height - textHeight) / 2));
        DrawRowText(label, description, textWidth);
        ImGui.SetCursorPos(start + new Vector2(width - controlWidth, (height - controlHeight) / 2));
        var changed = control();
        ImGui.SetCursorPos(start + new Vector2(0, height));
        ImGui.Dummy(Vector2.Zero);
        return changed;
    }

    /// <summary>A label and description with a switch on the right; the whole row toggles.</summary>
    public static bool Toggle(string label, string? description, ref bool value)
    {
        var width = ImGui.GetContentRegionAvail().X;
        var switchSize = Theme.Dp(40, 22);
        var start = ImGui.GetCursorScreenPos();
        var textWidth = width - switchSize.X - Theme.Dp(20);
        var textHeight = RowTextHeight(label, description, textWidth);
        var height = MathF.Max(textHeight, switchSize.Y);

        var clicked = ImGui.InvisibleButton(label, new Vector2(width, height));
        if (clicked)
            value = !value;
        var hovered = ImGui.IsItemHovered();
        var focused = ImGui.IsItemFocused();
        ImGui.SetCursorScreenPos(start + new Vector2(0, (height - textHeight) / 2));
        DrawRowText(label, description, textWidth);

        var drawList = ImGui.GetWindowDrawList();
        var track = new Vector2(start.X + width - switchSize.X, start.Y + ((height - switchSize.Y) / 2));
        var radius = switchSize.Y / 2;
        var trackColor = value ? Theme.Accent : hovered ? Theme.BorderStrong : Theme.SurfaceRaisedHover;
        drawList.AddRectFilled(track, track + switchSize, ImGui.GetColorU32(trackColor), radius);
        var knobX = value ? track.X + switchSize.X - radius : track.X + radius;
        drawList.AddCircleFilled(new Vector2(knobX, track.Y + radius), radius - Theme.Dp(3), ImGui.GetColorU32(value ? Theme.OnAccent : Theme.TextMuted));
        FocusRing(start - Theme.Dp(8, 6), start + new Vector2(width, height) + Theme.Dp(8, 6), Theme.Dp(10), focused);
        ImGui.SetCursorScreenPos(start + new Vector2(0, height));
        ImGui.Dummy(Vector2.Zero);
        return clicked;
    }

    /// <summary>A row of mutually exclusive choices on a dark track; the chosen one is a raised chip.</summary>
    public static bool Segmented(string id, string[] items, ref int index, float width = 0)
    {
        var size = new Vector2(width > 0 ? width : ImGui.GetContentRegionAvail().X, SegmentedHeight);
        var start = ImGui.GetCursorScreenPos();
        var drawList = ImGui.GetWindowDrawList();
        var inset = Theme.Dp(3);
        drawList.AddRectFilled(start, start + size, ImGui.GetColorU32(Theme.SurfaceHover), Theme.Dp(10));
        drawList.AddRect(start, start + size, ImGui.GetColorU32(Theme.Border), Theme.Dp(10), ImDrawFlags.None, Theme.Dp(1));

        var itemSize = new Vector2((size.X - (inset * 2)) / items.Length, size.Y - (inset * 2));
        var changed = false;
        ImGui.PushID(id);
        for (var i = 0; i < items.Length; i++)
        {
            var min = start + new Vector2(inset + (itemSize.X * i), inset);
            ImGui.SetCursorScreenPos(min);
            if (ImGui.InvisibleButton(items[i], itemSize) && i != index)
            {
                index = i;
                changed = true;
            }

            var selected = i == index;
            var hovered = ImGui.IsItemHovered();
            if (selected)
                drawList.AddRectFilled(min, min + itemSize, ImGui.GetColorU32(Theme.SurfaceRaisedHover), Theme.Dp(8));
            var color = selected || hovered ? Theme.Text : Theme.TextMuted;
            DrawCentered(drawList, Theme.SemiBold, Theme.SmallSize, min + (itemSize / 2), color, items[i]);
            FocusRing(min, min + itemSize, Theme.Dp(8));
        }

        ImGui.PopID();
        ImGui.SetCursorScreenPos(start);
        ImGui.Dummy(size);
        return changed;
    }

    public static float SegmentedHeight => Theme.Dp(36);

    /// <summary>A full-width choice with a title, a detail line and a radio mark on the right.</summary>
    public static unsafe bool RadioRow(string id, string title, string detail, bool selected)
    {
        var width = ImGui.GetContentRegionAvail().X;
        var size = new Vector2(width, Theme.Dp(52));
        var position = ImGui.GetCursorScreenPos();
        var clicked = ImGui.InvisibleButton(id, size);
        var hovered = ImGui.IsItemHovered();
        var drawList = ImGui.GetWindowDrawList();
        var middle = position.Y + (size.Y / 2);

        ImGui.PushFont(Theme.SemiBold, Theme.BodySize);
        var titleHeight = ImGui.CalcTextSize(title).Y;
        ImGui.PopFont();
        drawList.AddText(Theme.SemiBold.Handle, Theme.Dp(Theme.BodySize), new Vector2(position.X, middle - titleHeight + Theme.Dp(1)), ImGui.GetColorU32(Theme.Text), title);
        drawList.AddText(Theme.Regular.Handle, Theme.Dp(Theme.SmallSize), new Vector2(position.X, middle + Theme.Dp(3)), ImGui.GetColorU32(Theme.TextMuted), detail);

        var radius = Theme.Dp(9);
        var center = new Vector2(position.X + width - radius - Theme.Dp(2), middle);
        if (selected)
        {
            drawList.AddCircleFilled(center, radius, ImGui.GetColorU32(Theme.Accent), 32);
            drawList.AddCircleFilled(center, Theme.Dp(3.5f), ImGui.GetColorU32(Theme.OnAccent), 24);
        }
        else
        {
            drawList.AddCircle(center, radius - Theme.Dp(0.75f), ImGui.GetColorU32(hovered ? Theme.TextMuted : Theme.BorderStrong), 32, Theme.Dp(1.5f));
        }

        FocusRing(position - Theme.Dp(8, 0), position + size + Theme.Dp(8, 0), Theme.Dp(10));
        return clicked;
    }

    /// <summary>A full-width selectable row with a round icon, a title and a detail line.</summary>
    public static unsafe bool ListRow(string id, string icon, string title, string detail, bool selected, bool enabled = true)
    {
        var width = ImGui.GetContentRegionAvail().X;
        var size = new Vector2(width, Theme.Dp(64));
        var position = ImGui.GetCursorScreenPos();
        ImGui.BeginDisabled(!enabled);
        var clicked = ImGui.InvisibleButton(id, size);
        ImGui.EndDisabled();
        var hovered = enabled && ImGui.IsItemHovered();

        var drawList = ImGui.GetWindowDrawList();
        var rounding = Theme.Dp(12);
        var background = hovered || selected ? Theme.SurfaceHover : Theme.Surface;
        drawList.AddRectFilled(position, position + size, ImGui.GetColorU32(background), rounding);
        drawList.AddRect(position, position + size, ImGui.GetColorU32(selected ? Theme.Accent : Theme.Border), rounding, ImDrawFlags.None, Theme.Dp(selected ? 1.5f : 1));

        var padding = Theme.Dp(14);
        var middle = position.Y + (size.Y / 2);
        var iconCenter = new Vector2(position.X + padding + Theme.Dp(18), middle);
        drawList.AddCircleFilled(iconCenter, Theme.Dp(18), ImGui.GetColorU32(Theme.SurfaceRaised));
        DrawCentered(drawList, Theme.Regular, 18, iconCenter, enabled ? Theme.Text : Theme.TextFaint, icon);
        var textX = iconCenter.X + Theme.Dp(32);
        drawList.AddText(Theme.SemiBold.Handle, Theme.Dp(Theme.BodySize), new Vector2(textX, middle - Theme.Dp(20)), ImGui.GetColorU32(enabled ? Theme.Text : Theme.TextMuted), title);
        drawList.AddText(Theme.Regular.Handle, Theme.Dp(Theme.SmallSize), new Vector2(textX, middle + Theme.Dp(2)), ImGui.GetColorU32(enabled ? Theme.TextMuted : Theme.TextFaint), detail);
        if (selected)
            DrawCentered(drawList, Theme.Regular, 18, new Vector2(position.X + size.X - padding - Theme.Dp(9), middle), Theme.Accent, Icons.CircleCheck);

        FocusRing(position, position + size, rounding);
        return clicked && enabled;
    }

    /// <summary>Starts a centered modal without a title bar; call EndPopup only when it returns true.</summary>
    public static unsafe bool BeginDialog(string id, float width)
    {
        var viewport = ImGui.GetMainViewport();
        ImGui.SetNextWindowPos(viewport.Pos + (viewport.Size / 2), ImGuiCond.Always, new Vector2(0.5f, 0.5f));
        ImGui.SetNextWindowSize(new Vector2(Theme.Dp(width), 0));
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Theme.Dp(28, 24));
        ImGui.PushStyleColor(ImGuiCol.PopupBg, Theme.Surface);
        var open = ImGui.BeginPopupModal(id, (bool*)null, ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoSavedSettings);
        ImGui.PopStyleColor();
        ImGui.PopStyleVar();
        return open;
    }

    /// <summary>Starts a popup of <see cref="MenuItem"/> rows; call <see cref="EndMenu"/> only when it returns true.</summary>
    public static bool BeginMenu(string id, float width)
    {
        ImGui.SetNextWindowSize(new Vector2(Theme.Dp(width), 0));
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Theme.Dp(6, 6));
        ImGui.PushStyleColor(ImGuiCol.PopupBg, Theme.Surface);
        var open = ImGui.BeginPopup(id);
        ImGui.PopStyleColor();
        ImGui.PopStyleVar();
        if (open)
            ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, Theme.Dp(0, 2));
        return open;
    }

    public static void EndMenu()
    {
        ImGui.PopStyleVar();
        ImGui.EndPopup();
    }

    /// <summary>A row of a popup menu, an icon and a label across its width; closes the menu when chosen.</summary>
    public static unsafe bool MenuItem(string icon, string label, bool enabled = true)
    {
        var size = new Vector2(ImGui.GetContentRegionAvail().X, Theme.Dp(36));
        var position = ImGui.GetCursorScreenPos();
        ImGui.BeginDisabled(!enabled);
        var clicked = ImGui.InvisibleButton(label, size) && enabled;
        ImGui.EndDisabled();
        var drawList = ImGui.GetWindowDrawList();
        if (enabled && ImGui.IsItemHovered())
            drawList.AddRectFilled(position, position + size, ImGui.GetColorU32(Theme.SurfaceRaised), Theme.Dp(8));
        var color = ImGui.GetColorU32(enabled ? Theme.Text : Theme.TextFaint);
        DrawCentered(drawList, Theme.Regular, 16, position + new Vector2(Theme.Dp(20), size.Y / 2), color, icon);
        ImGui.PushFont(Theme.Regular, Theme.SmallSize + 1);
        var textHeight = ImGui.CalcTextSize(label).Y;
        ImGui.PopFont();
        drawList.AddText(Theme.Regular.Handle, Theme.Dp(Theme.SmallSize + 1), position + new Vector2(Theme.Dp(40), (size.Y - textHeight) / 2), color, label);
        FocusRing(position, position + size, Theme.Dp(8));
        if (clicked)
            ImGui.CloseCurrentPopup();
        return clicked;
    }

    /// <summary>
    /// A quiet message strip: an icon in the tone's color, the message and an action button, or
    /// a close button when <paramref name="closable"/>. Returns true when either is pressed.
    /// </summary>
    public static bool Notice(string id, string icon, string message, Vector4 tone, string? action = null, bool closable = false)
    {
        ImGui.PushStyleColor(ImGuiCol.ChildBg, Theme.Surface);
        ImGui.PushStyleColor(ImGuiCol.Border, Theme.Border);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Theme.Dp(16, 12));
        ImGui.PushStyleVar(ImGuiStyleVar.ChildRounding, Theme.Dp(12));
        ImGui.BeginChild(id, new Vector2(Fill, 0), ImGuiChildFlags.AutoResizeY | ImGuiChildFlags.AlwaysUseWindowPadding | ImGuiChildFlags.Borders, ImGuiWindowFlags.NoScrollbar);
        var buttonWidth = action is not null ? ButtonWidth(action, small: true) : closable ? Theme.Dp(28) : 0;
        var buttonHeight = action is not null ? ButtonHeight(small: true) : closable ? Theme.Dp(28) : 0;
        var available = ImGui.GetContentRegionAvail().X;
        var y = ImGui.GetCursorPosY();
        ImGui.PushFont(Theme.Regular, Theme.SmallSize);
        var lineHeight = ImGui.GetTextLineHeight();
        ImGui.PopFont();
        var textOffset = MathF.Max(0, (buttonHeight - lineHeight) / 2);

        ImGui.SetCursorPosY(y + textOffset);
        Text(icon, Theme.SmallSize, tone);
        ImGui.SameLine(0, Theme.Dp(12));
        ImGui.SetCursorPosY(y + textOffset);
        ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + available - buttonWidth - Theme.Dp(56));
        Text(message, Theme.SmallSize);
        ImGui.PopTextWrapPos();

        var clicked = false;
        if (buttonWidth > 0)
        {
            SameLineRight(buttonWidth);
            ImGui.SetCursorPosY(y);
            clicked = action is not null ? Button(action, small: true) : IconButton(Icons.X, "close", "Dismiss", 28);
        }

        ImGui.EndChild();
        ImGui.PopStyleVar(2);
        ImGui.PopStyleColor(2);
        return clicked;
    }

    /// <summary>Starts a rounded surface; always pair with <see cref="EndCard"/>.</summary>
    public static void BeginCard(string id, float width = Fill, float height = 0, Vector2? padding = null)
    {
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, padding ?? Theme.Dp(24, 22));
        var flags = ImGuiChildFlags.AlwaysUseWindowPadding | ImGuiChildFlags.Borders | (height == 0 ? ImGuiChildFlags.AutoResizeY : ImGuiChildFlags.None);
        ImGui.BeginChild(id, new Vector2(width, height), flags, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse);
        ImGui.PopStyleVar();
    }

    public static void EndCard() => ImGui.EndChild();

    /// <summary>Starts a transparent column, optionally limited and centered in the window.</summary>
    public static void BeginColumn(string id, float? maxWidth = null)
    {
        var available = ImGui.GetContentRegionAvail().X;
        var width = maxWidth is { } limit ? MathF.Min(available, Theme.Dp(limit)) : available;
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + ((available - width) / 2));
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        ImGui.BeginChild(id, new Vector2(width, 0), ImGuiChildFlags.AutoResizeY, ImGuiWindowFlags.NoBackground | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse);
        ImGui.PopStyleVar();
    }

    public static void EndColumn() => ImGui.EndChild();

    /// <summary>
    /// Starts a column centered both ways in the remaining space. Its height is only known once it
    /// is drawn, so it is placed with the height it had on the previous frame.
    /// </summary>
    public static void BeginCenteredColumn(string id, float maxWidth)
    {
        var height = ImGui.GetStateStorage().GetFloat(ImGui.GetID(id), 0);
        var top = MathF.Max(0, (ImGui.GetContentRegionAvail().Y - height) / 2);
        ImGui.SetCursorPosY(ImGui.GetCursorPosY() + top);
        BeginColumn(id, maxWidth);
    }

    public static void EndCenteredColumn(string id)
    {
        EndColumn();
        ImGui.GetStateStorage().SetFloat(ImGui.GetID(id), ImGui.GetItemRectSize().Y);
    }

    /// <summary>A numbered instruction line.</summary>
    public static void NumberedStep(int number, string text)
    {
        var position = ImGui.GetCursorScreenPos();
        var radius = Theme.Dp(12);
        var drawList = ImGui.GetWindowDrawList();
        var center = position + new Vector2(radius, radius);
        drawList.AddCircleFilled(center, radius, ImGui.GetColorU32(Theme.SurfaceRaised));
        DrawCentered(drawList, Theme.SemiBold, Theme.CaptionSize, center, Theme.Text, number.ToString(CultureInfo.InvariantCulture));
        ImGui.SetCursorScreenPos(position + new Vector2((radius * 2) + Theme.Dp(14), (radius * 2 - ImGui.GetTextLineHeight()) / 2));
        ImGui.BeginGroup();
        Text(text, color: Theme.TextMuted);
        ImGui.EndGroup();
        var bottom = MathF.Max(ImGui.GetItemRectMax().Y, position.Y + (radius * 2));
        ImGui.SetCursorScreenPos(new Vector2(position.X, bottom));
        ImGui.Dummy(new Vector2(0, Theme.Dp(2)));
    }

    /// <summary>A key drawn as a keycap, for the list of shortcuts.</summary>
    public static void Keycap(string key)
    {
        ImGui.PushFont(Theme.SemiBold, Theme.CaptionSize);
        var text = ImGui.CalcTextSize(key);
        ImGui.PopFont();
        var size = new Vector2(MathF.Max(text.X + Theme.Dp(14), Theme.Dp(26)), Theme.Dp(26));
        var position = ImGui.GetCursorScreenPos();
        var drawList = ImGui.GetWindowDrawList();
        drawList.AddRectFilled(position, position + size, ImGui.GetColorU32(Theme.SurfaceRaised), Theme.Dp(6));
        drawList.AddRect(position, position + size, ImGui.GetColorU32(Theme.BorderStrong), Theme.Dp(6), ImDrawFlags.None, Theme.Dp(1));
        DrawCentered(drawList, Theme.SemiBold, Theme.CaptionSize, position + (size / 2), Theme.Text, key);
        ImGui.Dummy(size);
    }

    /// <summary>Shortens <paramref name="text"/> with an ellipsis so it fits in <paramref name="width"/> pixels at the pushed font.</summary>
    public static string Ellipsize(string text, float width)
    {
        if (ImGui.CalcTextSize(text).X <= width)
            return text;
        for (var length = text.Length - 1; length > 0; length--)
        {
            var candidate = string.Concat(text.AsSpan(0, length).TrimEnd(), "…");
            if (ImGui.CalcTextSize(candidate).X <= width)
                return candidate;
        }

        return "…";
    }

    /// <summary>Draws the keyboard/gamepad focus outline around the last item when navigation is in use.</summary>
    /// <param name="focused">Whether the item is focused, when it is no longer the last item.</param>
    public static void FocusRing(Vector2 min, Vector2 max, float rounding, bool? focused = null)
    {
        if (!(focused ?? ImGui.IsItemFocused()) || !ImGui.GetIO().NavVisible)
            return;
        var offset = Theme.Dp(3, 3);
        ImGui.GetWindowDrawList().AddRect(min - offset, max + offset, ImGui.GetColorU32(Theme.Text), rounding + offset.X, ImDrawFlags.None, Theme.Dp(2));
    }

    public static void DrawCentered(ImDrawListPtr drawList, ImFontPtr font, float size, Vector2 center, Vector4 color, string text) =>
        DrawCentered(drawList, font, size, center, ImGui.GetColorU32(color), text);

    public static unsafe void DrawCentered(ImDrawListPtr drawList, ImFontPtr font, float size, Vector2 center, uint color, string text)
    {
        ImGui.PushFont(font, size);
        var extent = ImGui.CalcTextSize(text);
        ImGui.PopFont();
        drawList.AddText(font.Handle, Theme.Dp(size), center - (extent / 2), color, text);
    }

    /// <summary>
    /// Runs a Dear ImGui slider, which keeps its mouse, keyboard and gamepad handling, with its
    /// own drawing hidden, then draws a thin track and a round knob where its grab would be.
    /// </summary>
    private static unsafe void DrawSlider(string valueText, Action slider, float fraction)
    {
        var valueWidth = Theme.Dp(60);
        var transparent = Vector4.Zero;
        ImGui.PushStyleColor(ImGuiCol.FrameBg, transparent);
        ImGui.PushStyleColor(ImGuiCol.FrameBgHovered, transparent);
        ImGui.PushStyleColor(ImGuiCol.FrameBgActive, transparent);
        ImGui.PushStyleColor(ImGuiCol.SliderGrab, transparent);
        ImGui.PushStyleColor(ImGuiCol.SliderGrabActive, transparent);
        ImGui.PushStyleColor(ImGuiCol.Text, transparent);
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, Theme.Dp(0, 6));
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X - valueWidth);
        slider();
        ImGui.PopStyleVar();
        ImGui.PopStyleColor(6);

        var min = ImGui.GetItemRectMin();
        var max = ImGui.GetItemRectMax();
        var hovered = ImGui.IsItemHovered() || ImGui.IsItemActive();
        // Where Dear ImGui puts the grab's center: inside a 2 px border, half a grab from each end.
        var inset = 2 + (ImGui.GetStyle().GrabMinSize / 2);
        var left = min.X + inset;
        var right = max.X - inset;
        var middle = (min.Y + max.Y) / 2;
        var knob = left + ((right - left) * Math.Clamp(fraction, 0, 1));
        var track = Theme.Dp(4);
        var drawList = ImGui.GetWindowDrawList();
        drawList.AddRectFilled(new Vector2(left, middle - (track / 2)), new Vector2(right, middle + (track / 2)), ImGui.GetColorU32(Theme.SurfaceRaisedActive), track / 2);
        drawList.AddRectFilled(new Vector2(left, middle - (track / 2)), new Vector2(knob, middle + (track / 2)), ImGui.GetColorU32(Theme.Accent), track / 2);
        drawList.AddCircleFilled(new Vector2(knob, middle), Theme.Dp(hovered ? 9 : 8), ImGui.GetColorU32(Theme.Accent), 32);

        ImGui.PushFont(Theme.SemiBold, Theme.SmallSize);
        var textSize = ImGui.CalcTextSize(valueText);
        ImGui.PopFont();
        drawList.AddText(Theme.SemiBold.Handle, Theme.Dp(Theme.SmallSize), new Vector2(max.X + valueWidth - textSize.X, middle - (textSize.Y / 2)), ImGui.GetColorU32(Theme.Text), valueText);
    }

    private static float RowTextHeight(string label, string? description, float width)
    {
        ImGui.PushFont(Theme.SemiBold, Theme.BodySize);
        var height = ImGui.CalcTextSize(label, false, width).Y;
        ImGui.PopFont();
        if (description is null)
            return height;
        ImGui.PushFont(Theme.Regular, Theme.SmallSize);
        height += Theme.Dp(3) + ImGui.CalcTextSize(description, false, width).Y;
        ImGui.PopFont();
        return height;
    }

    private static void DrawRowText(string label, string? description, float width)
    {
        ImGui.BeginGroup();
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(0, Theme.Dp(3)));
        ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + width);
        Text(label, bold: true);
        if (description is not null)
            Text(description, Theme.SmallSize, Theme.TextMuted);
        ImGui.PopTextWrapPos();
        ImGui.PopStyleVar();
        ImGui.EndGroup();
    }

    private static List<string> WrapLines(string text, float width)
    {
        var lines = new List<string>();
        foreach (var paragraph in text.Split('\n'))
        {
            var line = new StringBuilder();
            foreach (var word in paragraph.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                var candidate = line.Length == 0 ? word : $"{line} {word}";
                if (line.Length > 0 && ImGui.CalcTextSize(candidate).X > width)
                {
                    lines.Add(line.ToString());
                    line.Clear().Append(word);
                }
                else
                {
                    line.Clear().Append(candidate);
                }
            }

            lines.Add(line.ToString());
        }

        return lines;
    }
}
