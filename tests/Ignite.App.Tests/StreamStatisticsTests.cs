using Hexa.NET.SDL3;
using Ignite.App.Streaming;
using Ignite.App.Video;

namespace Ignite.App.Tests;

public sealed class StreamStatisticsTests
{
    [Fact]
    public void Sample_ReportsBandwidthAndTheLastSecondsPacketLoss()
    {
        using var presenter = new VideoPresenter(default(SDLRendererPtr), 0);
        var clock = new SampleClock();
        var sampler = new StreamStatisticsSampler(clock);

        Assert.Null(sampler.Sample(presenter, "software", 5, (100, 0)));
        sampler.RecordFrame(125_000, recoveredWithFec: true);
        clock.Advance(TimeSpan.FromMilliseconds(999));
        Assert.Null(sampler.Sample(presenter, "software", 5, (950, 50), framesLost: 2));
        clock.Advance(TimeSpan.FromMilliseconds(1));
        var first = sampler.Sample(presenter, "software", 5, (950, 50), framesLost: 2)!;
        Assert.Equal(5.0, first.PacketLossPercent);
        Assert.Equal(1.0, first.VideoMbps);
        Assert.Equal(1, first.FecRecoveries);
        Assert.Equal(2, first.FramesLost);

        Assert.Same(first, sampler.Sample(presenter, "software", 5, (1950, 50)));
        clock.Advance(TimeSpan.FromSeconds(1));
        var second = sampler.Sample(presenter, "software", 5, (1950, 50))!;
        Assert.Equal(0.0, second.PacketLossPercent);
        Assert.Equal(0.0, second.VideoMbps);
    }

    private sealed class SampleClock : TimeProvider
    {
        private long _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public void Advance(TimeSpan elapsed) => _ticks += elapsed.Ticks;
    }
}
