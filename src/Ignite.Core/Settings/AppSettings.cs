using System.Text.Json.Serialization;
using Ignite.Protocol.Session;
using Ignite.Protocol.Stream;

namespace Ignite.Core.Settings;

/// <summary>
/// Stream resolutions. A PS5 rejects anything above 1080p at stream start
/// (docs/protocol/09-stream-connection.md#launch-spec).
/// </summary>
public enum Resolution
{
    P360,
    P540,
    P720,
    P1080,
}

public sealed record StreamQuality(
    [property: JsonConverter(typeof(ResolutionJsonConverter))] Resolution Resolution = Resolution.P1080,
    int Fps = 60,
    VideoCodec Codec = VideoCodec.Hevc,
    int? BitrateKbps = null)
{
    public (int Width, int Height) Size => Resolution switch
    {
        Resolution.P360 => (640, 360),
        Resolution.P540 => (960, 540),
        Resolution.P720 => (1280, 720),
        Resolution.P1080 => (1920, 1080),
        _ => throw new ArgumentOutOfRangeException(nameof(Resolution)),
    };

    /// <summary>Default bitrate per resolution when none is set, scaled for 60 fps.</summary>
    public int EffectiveBitrateKbps => BitrateKbps ?? Resolution switch
    {
        Resolution.P360 => 2000,
        Resolution.P540 => 6000,
        Resolution.P720 => 10000,
        Resolution.P1080 => 15000,
        _ => 15000,
    };

    public StreamOptions ToStreamOptions(bool dualSense, double maxReportedLoss)
    {
        var (width, height) = Size;
        return new StreamOptions(width, height, Fps, EffectiveBitrateKbps, Codec, dualSense, maxReportedLoss);
    }
}

/// <summary>Where the window was, in window coordinates, so the next start opens it there.</summary>
public sealed record WindowBounds(int X, int Y, int Width, int Height, bool Maximized);

public sealed record AppSettings
{
    public StreamQuality Quality { get; init; } = new();

    /// <summary>Set once the first-run setup (sign in, pair, pick a quality) was finished or skipped.</summary>
    public bool SetupCompleted { get; init; }

    public bool HardwareDecoding { get; init; } = true;

    public bool VSync { get; init; } = true;

    /// <summary>Applies the saved interpolation, sharpening and saturation settings.</summary>
    public bool ImageAdjustmentsEnabled { get; init; } = true;

    /// <summary>Shows interpolated pictures between the stream's own (docs/architecture.md#smooth-motion).</summary>
    [JsonConverter(typeof(SmoothMotionJsonConverter))]
    public SmoothMotionMode SmoothMotion { get; init; }

    public Sharpness Sharpness { get; init; }

    /// <summary>Picture saturation, 100 for unchanged (docs/architecture.md#picture-enhancement).</summary>
    public int SaturationPercent { get; init; } = 100;

    public bool Fullscreen { get; init; }

    /// <summary>Game audio volume from 0 to 100, set with the stream controls.</summary>
    public int Volume { get; init; } = 100;

    public bool Muted { get; init; }

    /// <summary>The launcher window's position and size when Ignite last closed, or null.</summary>
    public WindowBounds? Window { get; init; }

    /// <summary>Upper bound of the loss ratio reported to the console (docs/protocol/14-congestion.md).</summary>
    public double MaxReportedPacketLoss { get; init; } = 0.05;

    public string? FfmpegPath { get; init; }
}
