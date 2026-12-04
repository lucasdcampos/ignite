namespace Ignite.Protocol.Takion;

/// <summary>Receives what the console sends on a Takion connection. Called from the receive thread.</summary>
public interface ITakionHandler
{
    void OnData(TakionDataType type, ReadOnlySpan<byte> data);

    /// <summary>
    /// A video or audio datagram whose GMAC was verified. The payload is still encrypted; the
    /// handler may decrypt it in place, since the buffer is reused for the next datagram.
    /// </summary>
    void OnAvPacket(Span<byte> datagram, ulong keyPos);

    void OnClosed(Exception? exception);
}
