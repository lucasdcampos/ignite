namespace Ignite.Core.Settings;

/// <summary>Interpolation of 30 fps pictures (docs/architecture.md#smooth-motion).</summary>
public enum SmoothMotionMode
{
    Off,
    Fps60,
    Fps120,
}
