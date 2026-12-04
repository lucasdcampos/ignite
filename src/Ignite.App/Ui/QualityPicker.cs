using Ignite.Core.Settings;

namespace Ignite.App.Ui;

/// <summary>The three quality presets and a custom choice, as a list of radio rows.</summary>
internal static class QualityPicker
{
    private sealed record Option(QualityPreset Preset, string Title, string Detail);

    private static readonly Option[] Options =
    [
        new(QualityPreset.Performance, "Performance", "720p  ·  60 fps  ·  10 Mbps. Smoothest on Wi-Fi."),
        new(QualityPreset.Balanced, "Balanced", "1080p  ·  60 fps  ·  15 Mbps. Recommended."),
        new(QualityPreset.Quality, "Quality", "1080p  ·  60 fps  ·  30 Mbps. Best on a wired network."),
    ];

    /// <summary>Draws the choices; returns the preset the user picked this frame.</summary>
    /// <param name="custom">The custom choice is selected; set when the user picks it or <paramref name="current"/> is no preset.</param>
    public static QualityPreset? Draw(StreamQuality current, ref bool custom)
    {
        var selected = custom ? null : QualityPresets.Match(current);
        custom = selected is null;
        QualityPreset? picked = null;
        foreach (var option in Options)
        {
            if (Widgets.RadioRow(option.Title, option.Title, option.Detail, option.Preset == selected))
            {
                picked = option.Preset;
                custom = false;
            }

            Widgets.Divider();
        }

        if (Widgets.RadioRow("custom", "Custom", "Pick the resolution, frame rate, video format and bitrate.", custom))
            custom = true;
        return picked;
    }
}
