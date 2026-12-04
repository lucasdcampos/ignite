using Ignite.Core.Settings;

namespace Ignite.App.Ui;

/// <summary>The sharpness control of the settings screen and the stream settings.</summary>
internal static class SharpnessEditor
{
    private static readonly string[] Names = ["Off", "Low", "Medium", "High"];

    /// <summary>Draws the control; returns true when the user changed <paramref name="sharpness"/>.</summary>
    public static bool Draw(ref Sharpness sharpness, string description)
    {
        var index = (int)sharpness;
        Widgets.Label("Sharpness");
        var changed = Widgets.Segmented("sharpness", Names, ref index);
        Widgets.Text(description, Theme.SmallSize, Theme.TextFaint);
        sharpness = (Sharpness)index;
        return changed;
    }
}
