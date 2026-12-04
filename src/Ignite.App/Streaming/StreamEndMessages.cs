using Ignite.Protocol;
using Ignite.Protocol.Stream;
using Ignite.Psn;

namespace Ignite.App.Streaming;

/// <summary>Turns console disconnect reasons and connection errors into advice a player can act on.</summary>
internal static class StreamEndMessages
{
    public const string WatchedStreamEnded = "The stream you were watching has ended.";

    public const string SignInAgain = "PlayStation Network no longer accepts this sign-in. Sign in again in Settings, then try once more.";

    /// <summary>For a DISCONNECT message sent by the console.</summary>
    public static string ForDisconnect(string reason) =>
        reason.Contains("AvCap failed to initialize video", StringComparison.OrdinalIgnoreCase)
            ? $"Your PS5 could not start the video with these quality settings. Pick a lower quality in Settings. (Console: {reason})"
            : $"The console ended the stream: {reason}";

    /// <summary>For a stream that ended without a DISCONNECT message (lost or closed connection).</summary>
    public static string ForEnd(string reason) =>
        reason.StartsWith(StreamConnection.ConnectionLostReason, StringComparison.Ordinal)
            ? "The connection to your PS5 was lost. Check that it is still on and connected to the same network as this computer."
            : reason;

    public static string ForFailure(Exception error) => error switch
    {
        RemotePlayException { Error: RemotePlayError.InUse } =>
            "Your PS5 is busy: it is still closing the last session or another device is playing on it. Wait a few seconds and try again.",
        PsnException { NeedsSignIn: true } => SignInAgain,
        RemotePlayException { Error: RemotePlayError.NatTraversalFailed } =>
            "Could not open a direct path to your PS5: the routers on both sides block it. Sharing the console over a VPN still works in this case.",
        _ => $"Connection failed: {error.Message}",
    };
}
