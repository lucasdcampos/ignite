using Ignite.Core.Settings;

namespace Ignite.App.Ui;

/// <summary>The sharpness and saturation controls of the settings screen and the stream settings.</summary>
internal static class PictureEditor
{
    private static readonly string[] SharpnessNames = ["Off", "Low", "Medium", "High"];
    private static readonly string[] SaturationNames = ["Normal", "+15%", "+30%", "+50%"];
    private static readonly int[] SaturationValues = [100, 115, 130, 150];

    /// <summary>Draws both controls; returns the changed settings, or null when nothing changed.</summary>
    /// <param name="descriptions">Shows a line under each control.</param>
    public static AppSettings? Draw(AppSettings settings, bool descriptions)
    {
        var sharpness = (int)settings.Sharpness;
        Widgets.Label("Sharpness");
        var changed = Widgets.Segmented("sharpness", SharpnessNames, ref sharpness);
        if (descriptions)
            Widgets.Text("Makes the picture crisper. Adds no noticeable delay.", Theme.SmallSize, Theme.TextFaint);

        Widgets.Space(4);
        var saturation = Array.IndexOf(SaturationValues, settings.SaturationPercent);
        Widgets.Label("Color saturation");
        changed |= Widgets.Segmented("saturation", SaturationNames, ref saturation);
        if (descriptions)
            Widgets.Text("Makes colors more vivid.", Theme.SmallSize, Theme.TextFaint);

        return changed
            ? settings with { Sharpness = (Sharpness)sharpness, SaturationPercent = SaturationValues[Math.Max(0, saturation)] }
            : null;
    }
}
