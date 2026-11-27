using System.Buffers.Binary;

namespace Ignite.Protocol.Rudp;

/// <summary>Frame types of SCE RUDP (docs/protocol/17-rudp.md#frames).</summary>
public static class RudpFrameType
{
    public const ushort InitRequest = 0x8030;
    public const ushort InitResponse = 0xD000;
    public const ushort CookieRequest = 0x9030;
    public const ushort CookieResponse = 0xA030;
    public const ushort SessionMessage = 0x2030;
    public const ushort Data = 0x0230;
    public const ushort Ack = 0x2430;
    public const ushort Finish = 0xC000;
}

/// <summary>One SCE RUDP frame: its type and the data after the 8-byte header.</summary>
public readonly record struct RudpFrame(ushort Type, ReadOnlyMemory<byte> Data)
{
    public const int HeaderSize = 8;

    private const uint Magic = 0x244F244F;
    private const ushort ClientFlags = 0xC000;
    private const int MaxLength = 0x0FFF;

    public byte Subtype => (byte)(Type >> 8);

    public bool HasCounter => Data.Length >= 2;

    public ushort Counter => BinaryPrimitives.ReadUInt16BigEndian(Data.Span);

    /// <summary>Frames of these subtypes carry the acknowledged counter in data bytes 2–3.</summary>
    public bool HasAcknowledgement => Subtype is 0x12 or 0x24 or 0x26 or 0x36 && Data.Length >= 4;

    public ushort Acknowledged => BinaryPrimitives.ReadUInt16BigEndian(Data.Span[2..]);

    public static int SizeOf(int dataLength) => HeaderSize + dataLength;

    /// <summary>Writes the frame to <paramref name="destination"/> and returns the bytes written.</summary>
    public static int Write(Span<byte> destination, ushort type, ReadOnlySpan<byte> data)
    {
        var length = SizeOf(data.Length);
        if (length > MaxLength)
            throw new ArgumentException("RUDP frame data is too long.", nameof(data));

        BinaryPrimitives.WriteUInt16BigEndian(destination, (ushort)(ClientFlags | length));
        BinaryPrimitives.WriteUInt32BigEndian(destination[2..], Magic);
        BinaryPrimitives.WriteUInt16BigEndian(destination[6..], type);
        data.CopyTo(destination[HeaderSize..]);
        return length;
    }

    /// <summary>Splits a datagram into its frames. Datagrams that are not RUDP give no frames.</summary>
    public static List<RudpFrame> Parse(ReadOnlyMemory<byte> datagram)
    {
        var frames = new List<RudpFrame>();
        while (datagram.Length >= HeaderSize)
        {
            var header = datagram.Span;
            if (BinaryPrimitives.ReadUInt32BigEndian(header[2..]) != Magic)
                break;
            var length = BinaryPrimitives.ReadUInt16BigEndian(header) & MaxLength;
            if (length < HeaderSize)
                break;

            var dataLength = Math.Min(length, datagram.Length) - HeaderSize;
            frames.Add(new RudpFrame(BinaryPrimitives.ReadUInt16BigEndian(header[6..]), datagram.Slice(HeaderSize, dataLength)));
            datagram = datagram[(HeaderSize + dataLength)..];
        }

        return frames;
    }
}
