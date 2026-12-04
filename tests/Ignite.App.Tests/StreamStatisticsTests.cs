using Hexa.NET.SDL3;
using Ignite.App.Streaming;
using Ignite.App.Video;

namespace Ignite.App.Tests;

public sealed class StreamStatisticsTests
{
    [Fact]
    public async Task Sample_ReportsBandwidthAndTheLastSecondsPacketLoss()
    {
        using var presenter = new VideoPresenter(default(SDLRendererPtr), 0);
        var sampler = new StreamStatisticsSampler();

        Assert.Null(sampler.Sample(presenter, "software", 5, (100, 0)));
        sampler.RecordFrame(125_000, recoveredWithFec: true);
        await Task.Delay(TimeSpan.FromSeconds(1.05));
        var first = sampler.Sample(presenter, "software", 5, (950, 50), framesLost: 2)!;
        Assert.Equal(5.0, first.PacketLossPercent);
        Assert.InRange(first.VideoMbps, 0.8, 1.0);
        Assert.Equal(1, first.FecRecoveries);
        Assert.Equal(2, first.FramesLost);

        await Task.Delay(TimeSpan.FromSeconds(1.05));
        var second = sampler.Sample(presenter, "software", 5, (1950, 50))!;
        Assert.Equal(0.0, second.PacketLossPercent);
    }
}
