using Ignite.Protocol.Stream;

namespace Ignite.Protocol.Tests.Stream;

public class PacketStatsTests
{
    [Fact]
    public void CountsGapsAsLostAndKeepsTotalsAcrossSnapshots()
    {
        var stats = new PacketStats();
        foreach (var sequence in new ushort[] { 65534, 65535, 2, 3 })
            stats.Record(sequence);

        Assert.Equal((4, 2), stats.TakeSnapshot());
        stats.Record(5);
        stats.Record(4);

        Assert.Equal((2, 1), stats.TakeSnapshot());
        Assert.Equal((6L, 3L), stats.Totals);
    }

    [Fact]
    public void CapLimitsTheReportedLossRatio()
    {
        Assert.Equal(((ushort)95, (ushort)5), PacketStats.Cap(50, 50, 0.05));
        Assert.Equal(((ushort)99, (ushort)1), PacketStats.Cap(99, 1, 0.05));
    }
}
