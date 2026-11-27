using System.Net;
using System.Net.Sockets;

namespace Ignite.Protocol.Punch;

/// <summary>The client's own address on its LAN, as used for the LOCAL candidate.</summary>
public static class LocalRoute
{
    private static readonly IPEndPoint InternetProbe = new(IPAddress.Parse("8.8.8.8"), 53);

    /// <summary>
    /// Address of the interface that routes to the internet. Connecting a UDP socket only
    /// selects the route; nothing is sent.
    /// </summary>
    public static IPAddress Address()
    {
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            socket.Connect(InternetProbe);
            return ((IPEndPoint)socket.LocalEndPoint!).Address;
        }
        catch (SocketException)
        {
            return IPAddress.Loopback;
        }
    }
}
