namespace Ignite.App.Video;

internal enum PacerAction
{
    ShowPicture,
    ShowMidpoint,
}

/// <summary>
/// Decides when smooth motion shows the interpolated picture and when the real one
/// (docs/architecture.md#smooth-motion). When a picture arrives, the midpoint between it and
/// the previous one is shown at once and the picture itself half a picture interval later, so
/// pictures appear at twice the stream's rate for half an interval of added delay.
/// Times are in seconds.
/// </summary>
internal sealed class FramePacer
{
    private const int IntervalSamples = 9;
    private const int MinimumSamples = 3;
    // The midpoint and the picture each need at least one refresh of their own, with some slack
    // for arrival jitter; faster streams are shown as they come.
    private const double MinimumRefreshesPerPicture = 1.8;
    // A longer gap is a stall, not the stream's frame rate.
    private const double LongestInterval = 0.1;

    private readonly Queue<double> _intervals = new();
    private double? _lastArrival;
    private double? _pictureDue;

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

    /// <summary>The latest picture was preceded by an interpolated one.</summary>
    public bool Interpolating { get; private set; }

    /// <param name="canInterpolate">The previous picture is there to interpolate from.</param>
    public PacerAction OnPicture(double now, double refreshInterval, bool canInterpolate)
    {
        if (_lastArrival is { } last && now - last <= LongestInterval)
        {
            _intervals.Enqueue(now - last);
            if (_intervals.Count > IntervalSamples)
                _intervals.Dequeue();
        }

        _lastArrival = now;
        var interval = PictureInterval;
        Interpolating = canInterpolate && interval > 0 && interval >= MinimumRefreshesPerPicture * refreshInterval;
        _pictureDue = Interpolating ? now + (interval / 2) : null;
        return Interpolating ? PacerAction.ShowMidpoint : PacerAction.ShowPicture;
    }

    /// <summary>Called once per refresh without a new picture: true when the held picture is due.</summary>
    public bool OnRefresh(double now, double refreshInterval)
    {
        // Rounded to the nearest refresh, since whatever is drawn now appears at the next one.
        if (_pictureDue is not { } due || now + (refreshInterval / 2) < due)
            return false;
        _pictureDue = null;
        return true;
    }

    public void Reset()
    {
        _intervals.Clear();
        _lastArrival = null;
        _pictureDue = null;
        Interpolating = false;
    }
}
