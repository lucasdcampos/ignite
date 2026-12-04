using System.Numerics;
using System.Reflection;
using System.Runtime.InteropServices;
using Hexa.NET.ImGui;

namespace Ignite.App.Ui;

/// <summary>Colors, type scale and Dear ImGui style of the launcher.</summary>
internal static class Theme
{
    public const float BodySize = 16;
    public const float SmallSize = 14;
    public const float CaptionSize = 13;
    public const float HeadingSize = 20;
    public const float TitleSize = 28;

    // Navy surfaces follow the launcher background; white remains the primary action color.
    public static readonly Vector4 Background = Rgb(0x0B0E15);
    public static readonly Vector4 BackgroundGlow = Rgb(0x111D32);
    public static readonly Vector4 Surface = Rgb(0x131B28);
    public static readonly Vector4 SurfaceHover = Rgb(0x192438);
    public static readonly Vector4 SurfaceRaised = Rgb(0x202D43);
    public static readonly Vector4 SurfaceRaisedHover = Rgb(0x2A3B56);
    public static readonly Vector4 SurfaceRaisedActive = Rgb(0x344968);
    public static readonly Vector4 Border = Rgb(0x273349);
    public static readonly Vector4 BorderStrong = Rgb(0x3A4C68);
    public static readonly Vector4 Text = Rgb(0xF4F4F5);
    public static readonly Vector4 TextMuted = Rgb(0xA7B3C8);
    public static readonly Vector4 TextFaint = Rgb(0x75849B);
    public static readonly Vector4 Accent = Rgb(0xF4F4F5);
    public static readonly Vector4 AccentHover = Rgb(0xFFFFFF);
    public static readonly Vector4 AccentActive = Rgb(0xD4D4D8);
    public static readonly Vector4 Selection = Rgb(0x479CFF);
    public static readonly Vector4 HomeBackground = Rgb(0x0B0E15);
    public static readonly Vector4 HomeTopLeft = Rgb(0x0D121E);
    public static readonly Vector4 HomeTopRight = Rgb(0x111D32);
    public static readonly Vector4 HomeSurface = Rgb(0x11151E);
    public static readonly Vector4 HomeSurfaceTop = Rgb(0x171D29);
    public static readonly Vector4 HomeBorder = Rgb(0x252B37);

    /// <summary>Text and marks drawn on top of <see cref="Accent"/>.</summary>
    public static readonly Vector4 OnAccent = Rgb(0x0A0A0B);
    public static readonly Vector4 Success = Rgb(0x4ADE80);
    public static readonly Vector4 Warning = Rgb(0xFBBF24);
    public static readonly Vector4 Danger = Rgb(0xF87171);
    public static readonly Vector4 Shade = Rgb(0x000000, 0.6f);

    /// <summary>Background of what floats over the video: dark enough to read over a white picture.</summary>
    public static readonly Vector4 Overlay = Rgb(0x101A2A, 0.9f);

    /// <summary>Zero-terminated range list; the atlas keeps the pointer, so it is never freed.</summary>
    private static readonly unsafe uint* PrivateUseArea = CreateRanges(0xE000, 0xF8FF);

    public static ImFontPtr Regular { get; private set; }

    public static ImFontPtr SemiBold { get; private set; }

    /// <summary>Converts a size in design units to pixels at the current content scale.</summary>
    public static float Dp(float value) => value * ImGui.GetStyle().FontScaleDpi;

    public static Vector2 Dp(float x, float y) => new(Dp(x), Dp(y));

    public static uint U32(Vector4 color) => ImGui.ColorConvertFloat4ToU32(color);

    public static Vector4 WithAlpha(Vector4 color, float alpha) => color with { W = alpha };

    /// <summary>Loads Inter (text) with Lucide (icons) merged into each weight.</summary>
    public static void LoadFonts(ImGuiIOPtr io)
    {
        var icons = ReadAsset("Lucide.ttf");
        Regular = AddFont(io.Fonts, ReadAsset("Inter-Regular.ttf"), merge: false);
        AddFont(io.Fonts, icons, merge: true);
        SemiBold = AddFont(io.Fonts, ReadAsset("Inter-SemiBold.ttf"), merge: false);
        AddFont(io.Fonts, icons, merge: true);
        io.FontDefault = Regular;
    }

    /// <summary>Resets the style to the theme at the given content scale (1 = 96 dpi).</summary>
    public static void Apply(float scale)
    {
        var style = ImGui.GetStyle();
        ImGui.StyleColorsDark(style);
        style.FontSizeBase = BodySize;
        style.WindowPadding = new Vector2(16, 14);
        style.WindowBorderSize = 0;
        style.ChildBorderSize = 1;
        style.PopupBorderSize = 1;
        style.FrameBorderSize = 0;
        style.WindowRounding = 16;
        style.ChildRounding = 14;
        style.PopupRounding = 12;
        style.FrameRounding = 10;
        style.GrabRounding = 10;
        style.ScrollbarRounding = 10;
        style.FramePadding = new Vector2(14, 10);
        style.ItemSpacing = new Vector2(12, 10);
        style.ItemInnerSpacing = new Vector2(10, 8);
        style.SelectableTextAlign = new Vector2(0, 0.5f);
        style.ScrollbarSize = 10;
        style.GrabMinSize = 16;
        style.DisabledAlpha = 0.45f;
        style.ScaleAllSizes(scale);
        style.FontScaleDpi = scale;

        var colors = style.Colors;
        colors[(int)ImGuiCol.Text] = Text;
        colors[(int)ImGuiCol.TextDisabled] = TextFaint;
        colors[(int)ImGuiCol.WindowBg] = Background;
        colors[(int)ImGuiCol.ChildBg] = Surface;
        colors[(int)ImGuiCol.PopupBg] = SurfaceRaised;
        colors[(int)ImGuiCol.ModalWindowDimBg] = Shade;
        colors[(int)ImGuiCol.Border] = Border;
        colors[(int)ImGuiCol.FrameBg] = SurfaceRaised;
        colors[(int)ImGuiCol.FrameBgHovered] = SurfaceRaisedHover;
        colors[(int)ImGuiCol.FrameBgActive] = SurfaceRaisedActive;
        colors[(int)ImGuiCol.Button] = SurfaceRaised;
        colors[(int)ImGuiCol.ButtonHovered] = SurfaceRaisedHover;
        colors[(int)ImGuiCol.ButtonActive] = SurfaceRaisedActive;
        colors[(int)ImGuiCol.Header] = SurfaceRaised;
        colors[(int)ImGuiCol.HeaderHovered] = SurfaceRaisedHover;
        colors[(int)ImGuiCol.HeaderActive] = SurfaceRaisedActive;
        colors[(int)ImGuiCol.CheckMark] = Accent;
        colors[(int)ImGuiCol.SliderGrab] = Accent;
        colors[(int)ImGuiCol.SliderGrabActive] = AccentHover;
        colors[(int)ImGuiCol.ScrollbarBg] = Rgb(0x000000, 0);
        colors[(int)ImGuiCol.ScrollbarGrab] = SurfaceRaisedHover;
        colors[(int)ImGuiCol.ScrollbarGrabHovered] = SurfaceRaisedActive;
        colors[(int)ImGuiCol.ScrollbarGrabActive] = BorderStrong;
        colors[(int)ImGuiCol.Separator] = Border;
        colors[(int)ImGuiCol.TextSelectedBg] = Rgb(0xFFFFFF, 0.25f);
        colors[(int)ImGuiCol.NavCursor] = Text;
    }

    private static unsafe ImFontPtr AddFont(ImFontAtlasPtr atlas, byte[] data, bool merge)
    {
        var config = ImGui.ImFontConfig();
        config.MergeMode = merge;
        // Inter has its own glyphs in the private use area, which would hide the icons.
        if (!merge)
            config.GlyphExcludeRanges = PrivateUseArea;
        // Icons sit slightly high next to Inter's x-height.
        config.GlyphOffset = merge ? new Vector2(0, 3) : Vector2.Zero;
        // The atlas owns and frees the copy, so it must come from ImGui's allocator.
        var memory = ImGui.MemAlloc((nuint)data.Length);
        data.CopyTo(new Span<byte>(memory, data.Length));
        var font = atlas.AddFontFromMemoryTTF(memory, data.Length, BodySize, config);
        config.Destroy();
        return font;
    }

    private static unsafe uint* CreateRanges(uint first, uint last)
    {
        var ranges = (uint*)NativeMemory.Alloc(3, sizeof(uint));
        ranges[0] = first;
        ranges[1] = last;
        ranges[2] = 0;
        return ranges;
    }

    private static byte[] ReadAsset(string name)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream($"Ignite.App.Assets.Fonts.{name}")
            ?? throw new InvalidOperationException($"Missing embedded font {name}.");
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    private static Vector4 Rgb(uint rgb, float alpha = 1) =>
        new(((rgb >> 16) & 0xFF) / 255f, ((rgb >> 8) & 0xFF) / 255f, (rgb & 0xFF) / 255f, alpha);
}
