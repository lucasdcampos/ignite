using System.Net.Sockets;
using System.Security.Cryptography;
using Ignite.Protocol;
using Ignite.Psn;

namespace Ignite.App;

/// <summary>
/// Exceptions a network operation can end with for reasons outside the app (the console, PSN,
/// the network, a bad answer). They are shown to the user; anything else is a bug and crashes.
/// </summary>
internal static class ExpectedFailure
{
    public static bool Matches(Exception error) => error is RemotePlayException
        or PsnException
        or HttpRequestException
        or IOException
        or SocketException
        or CryptographicException
        or FormatException
        or ArgumentException
        // FFmpeg reports a decoder that cannot be opened this way.
        or InvalidOperationException;
}
