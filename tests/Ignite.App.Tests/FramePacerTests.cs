using Ignite.App.Video;
using Ignite.Core.Settings;

namespace Ignite.App.Tests;

public sealed class FramePacerTests
{
    private const double Refresh120 = 1.0 / 120;
    private const double Interval30 = 1.0 / 30;

    [Fact]
    public void PicturesAreShownAsTheyComeUntilTheRateIsKnown()
    {
        var pacer = new FramePacer();
        Assert.Equal(1, pacer.OnPicture(0, Refresh120, false, SmoothMotionMode.Fps120));
        Assert.Equal(1, pacer.OnPicture(Interval30, Refresh120, true, SmoothMotionMode.Fps120));
        Assert.Equal(0, pacer.PictureInterval);
    }

    [Theory]
    [InlineData(SmoothMotionMode.Fps60, 60, 2)]
    [InlineData(SmoothMotionMode.Fps60, 120, 2)]
    [InlineData(SmoothMotionMode.Fps60, 144, 2)]
    [InlineData(SmoothMotionMode.Fps120, 120, 4)]
    [InlineData(SmoothMotionMode.Fps120, 144, 4)]
    [InlineData(SmoothMotionMode.Fps120, 240, 4)]
    [InlineData(SmoothMotionMode.Fps120, 60, 2)]
    [InlineData(SmoothMotionMode.Fps120, 90, 2)]
    [InlineData(SmoothMotionMode.Fps120, 30, 1)]
    [InlineData(SmoothMotionMode.Off, 120, 1)]
    public void ModeAndDisplayChooseTheCadence(SmoothMotionMode mode, double refreshHz, int steps)
    {
        var refresh = 1 / refreshHz;
        var pacer = Warm(Interval30, refresh, mode, out var now);
        Assert.Equal(1f / steps, pacer.OnPicture(now, refresh, true, mode));
        Assert.Equal(steps > 1, pacer.Interpolating);
        Assert.Equal(Interval30, pacer.PictureInterval, 6);

        var expectedStep = 2;
        for (var time = now + refresh; time < now + Interval30; time += refresh)
        {
            if (pacer.OnRefresh(time, refresh) is not { } position)
                continue;
            Assert.Equal(expectedStep / (float)steps, position);
            var expectedDelay = (expectedStep - 1) * Interval30 / steps;
            Assert.InRange(time - now, expectedDelay - (refresh / 2) - 1e-9, expectedDelay + (refresh / 2) + 1e-9);
            expectedStep++;
        }

        Assert.Equal(steps + 1, expectedStep);
        Assert.Null(pacer.OnRefresh(now + 1, refresh));
    }

    [Fact]
    public void OneHundredTwentyFpsShowsEachQuarterThenTheRealPicture()
    {
        var pacer = Warm(Interval30, Refresh120, SmoothMotionMode.Fps120, out var now);
        Assert.Equal(0.25f, pacer.OnPicture(now, Refresh120, true, SmoothMotionMode.Fps120));
        Assert.Null(pacer.OnRefresh(now, Refresh120));
        Assert.Equal(0.5f, pacer.OnRefresh(now + Refresh120, Refresh120));
        Assert.Equal(0.75f, pacer.OnRefresh(now + (2 * Refresh120), Refresh120));
        Assert.Equal(1f, pacer.OnRefresh(now + (3 * Refresh120), Refresh120));
        Assert.Null(pacer.OnRefresh(now + (4 * Refresh120), Refresh120));
    }

    [Theory]
    [InlineData(SmoothMotionMode.Off, 0, 30)]
    [InlineData(SmoothMotionMode.Fps60, 30, 30)]
    [InlineData(SmoothMotionMode.Fps120, 90, 30)]
    public void ASecondContainsTheExpectedNumberOfPictures(SmoothMotionMode mode, int expectedGenerated, int expectedReal)
    {
        var pacer = Warm(Interval30, Refresh120, mode, out var start);
        var generated = 0;
        var real = 0;
        for (var refresh = 0; refresh < 120; refresh++)
        {
            var now = start + (refresh * Refresh120);
            var position = refresh % 4 == 0
                ? pacer.OnPicture(now, Refresh120, true, mode)
                : pacer.OnRefresh(now, Refresh120);
            if (position < 1)
                generated++;
            else if (position == 1)
                real++;
        }

        Assert.Equal(expectedGenerated, generated);
        Assert.Equal(expectedReal, real);
    }

    [Theory]
    [InlineData(SmoothMotionMode.Fps60, 60)]
    [InlineData(SmoothMotionMode.Fps60, 144)]
    [InlineData(SmoothMotionMode.Fps120, 60)]
    [InlineData(SmoothMotionMode.Fps120, 120)]
    [InlineData(SmoothMotionMode.Fps120, 240)]
    public void SixtyFpsStreamsAreShownAsTheyCome(SmoothMotionMode mode, double refreshHz)
    {
        var refresh = 1 / refreshHz;
        var pacer = Warm(1.0 / 60, refresh, mode, out var now);
        Assert.Equal(1, pacer.OnPicture(now, refresh, true, mode));
        Assert.False(pacer.Interpolating);
        Assert.Null(pacer.OnRefresh(now + 1, refresh));
    }

    [Fact]
    public void AnEarlyPictureReplacesAllHeldSteps()
    {
        var pacer = Warm(Interval30, Refresh120, SmoothMotionMode.Fps120, out var now);
        pacer.OnPicture(now, Refresh120, true, SmoothMotionMode.Fps120);
        var early = now + (Interval30 * 0.4);
        Assert.Equal(0.25f, pacer.OnPicture(early, Refresh120, true, SmoothMotionMode.Fps120));
        Assert.Null(pacer.OnRefresh(early, Refresh120));
        Assert.Equal(0.5f, pacer.OnRefresh(early + Refresh120, Refresh120));
    }

    [Fact]
    public void MissedRefreshesSkipOldStepsWithoutQueuingThem()
    {
        var pacer = Warm(Interval30, Refresh120, SmoothMotionMode.Fps120, out var now);
        pacer.OnPicture(now, Refresh120, true, SmoothMotionMode.Fps120);
        Assert.Equal(0.75f, pacer.OnRefresh(now + (2 * Refresh120), Refresh120));
        Assert.Null(pacer.OnRefresh(now + (2 * Refresh120), Refresh120));
        Assert.Equal(1f, pacer.OnRefresh(now + 1, Refresh120));
        Assert.Null(pacer.OnRefresh(now + 2, Refresh120));
    }

    [Fact]
    public void StallsKeepTheMeasuredRateButDoNotInterpolateOldPictures()
    {
        var pacer = Warm(Interval30, Refresh120, SmoothMotionMode.Fps120, out var now);
        var resumed = now + 2;
        Assert.Equal(1, pacer.OnPicture(resumed, Refresh120, true, SmoothMotionMode.Fps120));
        Assert.Equal(Interval30, pacer.PictureInterval, 6);
        Assert.Null(pacer.OnRefresh(resumed + Refresh120, Refresh120));
        Assert.Equal(0.25f, pacer.OnPicture(resumed + Interval30, Refresh120, true, SmoothMotionMode.Fps120));
    }

    [Fact]
    public void WithoutThePreviousPictureNothingIsInterpolated()
    {
        var pacer = Warm(Interval30, Refresh120, SmoothMotionMode.Fps120, out var now);
        Assert.Equal(1, pacer.OnPicture(now, Refresh120, false, SmoothMotionMode.Fps120));
        Assert.False(pacer.Interpolating);
        Assert.Null(pacer.OnRefresh(now + Interval30, Refresh120));
    }

    [Fact]
    public void MedianRejectsIsolatedArrivalJitter()
    {
        var pacer = Warm(Interval30, Refresh120, SmoothMotionMode.Fps120, out var now);
        Assert.Equal(0.25f, pacer.OnPicture(now + 0.005, Refresh120, true, SmoothMotionMode.Fps120));
        Assert.Equal(Interval30, pacer.PictureInterval, 6);
    }

    [Fact]
    public void ResetForgetsTheRateAndPendingSteps()
    {
        var pacer = Warm(Interval30, Refresh120, SmoothMotionMode.Fps120, out var now);
        pacer.OnPicture(now, Refresh120, true, SmoothMotionMode.Fps120);
        pacer.Reset();
        Assert.Null(pacer.OnRefresh(now + 1, Refresh120));
        Assert.False(pacer.Interpolating);
        Assert.Equal(1, pacer.OnPicture(now, Refresh120, true, SmoothMotionMode.Fps120));
        Assert.Equal(0, pacer.PictureInterval);
    }

    private static FramePacer Warm(double interval, double refresh, SmoothMotionMode mode, out double next)
    {
        var pacer = new FramePacer();
        for (var i = 0; i < 10; i++)
            pacer.OnPicture(i * interval, refresh, true, mode);
        next = 10 * interval;
        return pacer;
    }
}
