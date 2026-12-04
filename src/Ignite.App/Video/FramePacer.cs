using Ignite.Core.Settings;

namespace Ignite.App.Video;

/// <summary>
/// Schedules two or four pictures per source interval, starting with an intermediate picture
/// at arrival and ending with the real picture (docs/architecture.md#smooth-motion).
/// Times are in seconds; positions go from the previous picture (0) to the latest (1).
/// </summary>
internal sealed class FramePacer
{
    private const int IntervalSamples = 9;
    private const int MinimumSamples = 3;
    // Leave room for 30 fps arrival jitter, but pass 60 fps streams through in either mode.
    private const double MinimumPictureInterval = 1.0 / 40;
    private const double LongestInterval = 0.1;
    private const double RefreshSlack = 0.2;

    private readonly Queue<double> _intervals = new();
    private double? _lastArrival;
    private double _sequenceStart;
    private double _stepInterval;
    private int _steps = 1;
    private int _nextStep = 2;

    /// <summary>Median time between the latest pictures, or 0 before there are enough of them.</summary>
    public double PictureInterval
    {
        get
        {
            if (_intervals.Count < MinimumSamples)
                return 0;
            var sorted = _intervals.Order().ToArray();
            return sorted[sorted.Length / 2];
        }
    }

    public bool Interpolating => _steps > 1;

    /// <summary>Starts a new pair, replacing any pending steps; returns its first position.</summary>
    public float OnPicture(double now, double refreshInterval, bool canInterpolate, SmoothMotionMode mode)
    {
        var elapsed = _lastArrival is { } last ? now - last : double.PositiveInfinity;
        var recentPrevious = elapsed is > 0 and <= LongestInterval;
        if (recentPrevious)
        {
            _intervals.Enqueue(elapsed);
            if (_intervals.Count > IntervalSamples)
                _intervals.Dequeue();
        }

        _lastArrival = now;
        var interval = PictureInterval;
        _steps = 1;
        if (canInterpolate && recentPrevious && interval >= MinimumPictureInterval)
        {
            if (mode == SmoothMotionMode.Fps120 && interval >= (4 - RefreshSlack) * refreshInterval)
                _steps = 4;
            else if (mode is SmoothMotionMode.Fps60 or SmoothMotionMode.Fps120 && interval >= (2 - RefreshSlack) * refreshInterval)
                _steps = 2;
        }

        _sequenceStart = now;
        _stepInterval = interval / _steps;
        _nextStep = 2;
        return 1f / _steps;
    }

    /// <summary>Returns the latest due position, skipping missed steps, or null when none is due.</summary>
    public float? OnRefresh(double now, double refreshInterval)
    {
        if (_nextStep > _steps)
            return null;
        // Whatever is drawn now appears at the next refresh: round to the nearest one.
        var step = Math.Min(_steps, 1 + (int)Math.Floor((now + (refreshInterval / 2) - _sequenceStart) / _stepInterval));
        if (step < _nextStep)
            return null;
        _nextStep = step + 1;
        return step / (float)_steps;
    }

    public void Reset()
    {
        _intervals.Clear();
        _lastArrival = null;
        _steps = 1;
        _nextStep = 2;
    }
}
