namespace Ignite.Protocol.Stream;

/// <summary>Path MTU and round-trip time measured by senkusha (docs/protocol/10-senkusha.md).</summary>
public sealed record NetworkProbe(int MtuIn, int MtuOut, int RttMilliseconds)
{
    public static readonly NetworkProbe LanDefault = new(1454, 1454, 1);

    /// <summary>
    /// Used when senkusha fails over the internet: the LAN MTU, since the MTU tests are not
    /// implemented, with the RTT of a typical internet path instead of a LAN's
    /// (docs/protocol/10-senkusha.md).
    /// </summary>
    public static readonly NetworkProbe InternetDefault = new(1454, 1454, 30);
}
