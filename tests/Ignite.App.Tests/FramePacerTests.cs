using Ignite.App.Video;

namespace Ignite.App.Tests;

public sealed class FramePacerTests
{
    private const double Refresh144 = 1.0 / 144;
    private const double Refresh60 = 1.0 / 60;
    private const double Interval30 = 1.0 / 30;

    [Fact]
    public void PicturesAreShownAsTheyComeUntilTheRateIsKnown()
    {
        var pacer = new FramePacer();
        Assert.Equal(PacerAction.ShowPicture, pacer.OnPicture(0, Refresh144, canInterpolate: false));
        Assert.Equal(PacerAction.ShowPicture, pacer.OnPicture(Interval30, Refresh144, canInterpolate: true));
        Assert.Equal(0, pacer.PictureInterval);
    }

    [Fact]
    public void ThirtyFpsGetsAMidpointAtArrivalAndThePictureHalfAnIntervalLater()
    {
        var pacer = Warm(Interval30, Refresh144, out var now);

        Assert.Equal(PacerAction.ShowMidpoint, pacer.OnPicture(now, Refresh144, canInterpolate: true));
        Assert.True(pacer.Interpolating);
        Assert.Equal(Interval30, pacer.PictureInterval, 6);

        var shownAt = RefreshUntilDue(pacer, now, Refresh144);
        Assert.InRange(shownAt - now, (Interval30 / 2) - (Refresh144 / 2), (Interval30 / 2) + (Refresh144 / 2));
    }

    [Fact]
    public void OnASixtyHertzDisplayThirtyFpsBecomesSixty()
    {
        var pacer = Warm(Interval30, Refresh60, out var now);

        Assert.Equal(PacerAction.ShowMidpoint, pacer.OnPicture(now, Refresh60, canInterpolate: true));
        // Midpoint on this refresh, the picture on the next one.
        Assert.False(pacer.OnRefresh(now, Refresh60));
        Assert.True(pacer.OnRefresh(now + Refresh60, Refresh60));
    }

    [Fact]
    public void StreamsAboveHalfTheRefreshRateAreNotInterpolated()
    {
        var pacer = Warm(1.0 / 60, Refresh60, out var now);

        Assert.Equal(PacerAction.ShowPicture, pacer.OnPicture(now, Refresh60, canInterpolate: true));
        Assert.False(pacer.Interpolating);
        Assert.False(pacer.OnRefresh(now + 1, Refresh60));
    }

    [Fact]
    public void AnEarlyPictureReplacesTheHeldOne()
    {
        var pacer = Warm(Interval30, Refresh144, out var now);
        pacer.OnPicture(now, Refresh144, canInterpolate: true);

        // The next picture comes before the held one was due: its midpoint is shown instead.
        var early = now + (Interval30 * 0.4);
        Assert.Equal(PacerAction.ShowMidpoint, pacer.OnPicture(early, Refresh144, canInterpolate: true));
        Assert.False(pacer.OnRefresh(early + Refresh144, Refresh144));
        Assert.True(pacer.OnRefresh(early + (Interval30 / 2), Refresh144));
    }

    [Fact]
    public void TheHeldPictureIsShownOnlyOnce()
    {
        var pacer = Warm(Interval30, Refresh144, out var now);
        pacer.OnPicture(now, Refresh144, canInterpolate: true);

        Assert.True(pacer.OnRefresh(now + (Interval30 / 2), Refresh144));
        Assert.False(pacer.OnRefresh(now + (Interval30 / 2) + Refresh144, Refresh144));
    }

    [Fact]
    public void StallsDoNotCountAsTheFrameRate()
    {
        var pacer = Warm(Interval30, Refresh144, out var now);
        pacer.OnPicture(now + 2, Refresh144, canInterpolate: true);

        Assert.Equal(Interval30, pacer.PictureInterval, 6);
    }

    [Fact]
    public void WithoutThePreviousPictureThereIsNoMidpoint()
    {
        var pacer = Warm(Interval30, Refresh144, out var now);

        Assert.Equal(PacerAction.ShowPicture, pacer.OnPicture(now, Refresh144, canInterpolate: false));
        Assert.False(pacer.OnRefresh(now + Interval30, Refresh144));
    }

    [Fact]
    public void ResetForgetsTheRate()
    {
        var pacer = Warm(Interval30, Refresh144, out var now);
        pacer.Reset();

        Assert.Equal(PacerAction.ShowPicture, pacer.OnPicture(now, Refresh144, canInterpolate: true));
        Assert.Equal(0, pacer.PictureInterval);
    }

    /// <summary>Feeds pictures at a steady interval; <paramref name="next"/> is when the next one is due.</summary>
    private static FramePacer Warm(double interval, double refresh, out double next)
    {
        var pacer = new FramePacer();
        for (var i = 0; i < 5; i++)
            pacer.OnPicture(i * interval, refresh, canInterpolate: false);
        next = 5 * interval;
        return pacer;
    }

    private static double RefreshUntilDue(FramePacer pacer, double start, double refresh)
    {
        for (var now = start + refresh; now < start + 1; now += refresh)
        {
            if (pacer.OnRefresh(now, refresh))
                return now;
        }

        throw new InvalidOperationException("The picture never became due.");
    }
}
