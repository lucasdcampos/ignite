using Ignite.Core.Settings;

namespace Ignite.App.Ui;

/// <summary>
/// The picture controls that apply at once, drawn the same way in the settings screen and the
/// stream settings: VSync and, where the GPU filters run, smooth motion, sharpness and saturation.
/// </summary>
internal static class PictureEditor
{
    private static readonly string[] SharpnessNames = ["Off", "Low", "Medium", "High"];
    private static readonly string[] SaturationNames = ["Normal", "+15%", "+30%", "+50%"];
    private static readonly int[] SaturationValues = [100, 115, 130, 150];

    /// <summary>The GPU filters need the Direct3D 11 renderer (docs/architecture.md#smooth-motion).</summary>
    public static bool FiltersAvailable => OperatingSystem.IsWindows();

    /// <summary>Draws the controls; returns the changed settings, or null when nothing changed.</summary>
    /// <param name="descriptions">Shows a line under the segmented controls.</param>
    public static AppSettings? Draw(AppSettings settings, bool descriptions)
    {
        var vsync = settings.VSync;
        var changed = Widgets.Toggle("VSync", "Avoids tearing. Turn it off for the lowest possible delay.", ref vsync);
        if (!FiltersAvailable)
            return changed ? settings with { VSync = vsync } : null;

        var smoothMotion = settings.SmoothMotion;
        changed |= Widgets.Toggle(
            "Smooth motion (experimental)",
            "Shows a 30 fps stream at 60 fps: choose 30 fps in the quality. Adds about 20 ms of delay.",
            ref smoothMotion);

        Widgets.Space(4);
        var sharpness = (int)settings.Sharpness;
        Widgets.Label("Sharpness");
        changed |= Widgets.Segmented("sharpness", SharpnessNames, ref sharpness);
        if (descriptions)
            Widgets.Text("Makes the picture crisper. Adds no noticeable delay.", Theme.SmallSize, Theme.TextFaint);

        Widgets.Space(4);
        var saturation = Array.IndexOf(SaturationValues, settings.SaturationPercent);
        Widgets.Label("Color saturation");
        changed |= Widgets.Segmented("saturation", SaturationNames, ref saturation);
        if (descriptions)
            Widgets.Text("Makes colors more vivid.", Theme.SmallSize, Theme.TextFaint);

        return changed
            ? settings with
            {
                VSync = vsync,
                SmoothMotion = smoothMotion,
                Sharpness = (Sharpness)sharpness,
                SaturationPercent = SaturationValues[Math.Max(0, saturation)],
            }
            : null;
    }
}
