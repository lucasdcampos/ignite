using Hexa.NET.ImGui;
using Ignite.Core.Settings;

namespace Ignite.App.Ui;

/// <summary>
/// The picture controls that apply at once, drawn the same way in the settings screen and the
/// stream settings: VSync and, where the GPU filters run, smooth motion, sharpness and saturation.
/// </summary>
internal static class PictureEditor
{
    private const float ChoiceWidth = 300;
    private static readonly string[] SharpnessNames = ["Off", "Low", "Medium", "High"];
    private static readonly string[] SaturationNames = ["Normal", "+15%", "+30%", "+50%"];
    private static readonly string[] SmoothMotionNames = ["Off", "2×", "4×"];
    private static readonly int[] SaturationValues = [100, 115, 130, 150];

    /// <summary>The GPU filters need the Direct3D 11 renderer (docs/architecture.md#smooth-motion).</summary>
    public static bool FiltersAvailable => OperatingSystem.IsWindows();

    /// <summary>Draws the controls as rows split by dividers; returns the changed settings, or null when nothing changed.</summary>
    /// <param name="compact">Puts each row of choices under its label and leaves out most descriptions, for the narrow stream settings.</param>
    public static AppSettings? Draw(AppSettings settings, bool compact)
    {
        var vsync = settings.VSync;
        var changed = Widgets.Toggle("VSync", compact ? null : "Avoids tearing. Turn it off for the lowest possible delay.", ref vsync);
        if (!FiltersAvailable)
            return changed ? settings with { VSync = vsync } : null;

        Widgets.Divider();
        var imageAdjustments = settings.ImageAdjustmentsEnabled;
        changed |= Widgets.Toggle(
            "Image adjustments",
            compact ? "Toggle with F2 while streaming." : "Applies smooth motion, sharpness and color saturation. Toggle with F2 while streaming.",
            ref imageAdjustments);

        ImGui.BeginDisabled(!imageAdjustments);
        Widgets.Divider();
        var smoothMotion = (int)settings.SmoothMotion;
        changed |= Choice(
            "Smooth motion",
            "Experimental. Choose 30 fps in Quality. Adds about 17 ms at 2× or 25 ms at 4×, plus GPU time. Output follows the display's refresh rate.",
            SmoothMotionNames, ref smoothMotion, compact);

        Widgets.Divider();
        var sharpness = (int)settings.Sharpness;
        changed |= Choice("Sharpness", "Makes the picture crisper.", SharpnessNames, ref sharpness, compact);

        Widgets.Divider();
        var saturation = Math.Max(0, Array.IndexOf(SaturationValues, settings.SaturationPercent));
        changed |= Choice("Color saturation", "Makes colors more vivid.", SaturationNames, ref saturation, compact);
        ImGui.EndDisabled();

        return changed
            ? settings with
            {
                VSync = vsync,
                ImageAdjustmentsEnabled = imageAdjustments,
                SmoothMotion = imageAdjustments ? (SmoothMotionMode)smoothMotion : settings.SmoothMotion,
                Sharpness = imageAdjustments ? (Sharpness)sharpness : settings.Sharpness,
                SaturationPercent = imageAdjustments ? SaturationValues[saturation] : settings.SaturationPercent,
            }
            : null;
    }

    private static bool Choice(string label, string description, string[] names, ref int index, bool compact)
    {
        if (compact)
        {
            Widgets.Text(label, bold: true);
            return Widgets.Segmented(label, names, ref index);
        }

        var width = Theme.Dp(ChoiceWidth);
        var chosen = index;
        var changed = Widgets.Row(label, description, width, Widgets.SegmentedHeight, () => Widgets.Segmented(label, names, ref chosen, width));
        index = chosen;
        return changed;
    }
}
