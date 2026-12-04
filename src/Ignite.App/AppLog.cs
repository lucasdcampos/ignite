using System.Net;
using System.Runtime.InteropServices;
using Ignite.Protocol.Stream;
using Microsoft.Extensions.Logging;

namespace Ignite.App;

/// <summary>The app's log messages (docs/architecture.md#diagnostics).</summary>
internal static partial class AppLog
{
    [LoggerMessage(Level = LogLevel.Information, Message = "Ignite {Version} on {Os} ({Architecture}), .NET {Runtime}, FFmpeg {Ffmpeg}")]
    public static partial void Started(this ILogger logger, string version, string os, Architecture architecture, Version runtime, string ffmpeg);

    [LoggerMessage(Level = LogLevel.Information, Message = "Renderer {Renderer}, display at {RefreshRate} Hz, content scale {Scale}")]
    public static partial void Display(this ILogger logger, string renderer, float refreshRate, float scale);

    [LoggerMessage(Level = LogLevel.Critical, Message = "Ignite crashed")]
    public static partial void Crashed(this ILogger logger, Exception? error);

    [LoggerMessage(Level = LogLevel.Error, Message = "A background task failed unobserved")]
    public static partial void UnobservedTask(this ILogger logger, Exception error);

    [LoggerMessage(Level = LogLevel.Error, Message = "FFmpeg could not be loaded")]
    public static partial void FfmpegFailed(this ILogger logger, Exception error);

    [LoggerMessage(Level = LogLevel.Information, Message = "Connecting to {Console} at {Address} on the local network: {Options}")]
    public static partial void ConnectingLocally(this ILogger logger, string console, IPAddress address, StreamOptions options);

    [LoggerMessage(Level = LogLevel.Information, Message = "Requested stream: {Options}")]
    public static partial void Requested(this ILogger logger, StreamOptions options);

    [LoggerMessage(Level = LogLevel.Information, Message = "The console reports Remote Play in use; retrying")]
    public static partial void RetryingInUse(this ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "Watching a friend's stream from {Client}")]
    public static partial void Watching(this ILogger logger, IPAddress client);

    [LoggerMessage(Level = LogLevel.Information, Message = "Streaming (RTT {Rtt} ms)")]
    public static partial void Streaming(this ILogger logger, int rtt);

    [LoggerMessage(Level = LogLevel.Information, Message = "Stream info: {Profiles}, audio {Channels} ch at {SampleRate} Hz")]
    public static partial void StreamInfo(this ILogger logger, ProfileList profiles, int channels, int sampleRate);

    [LoggerMessage(Level = LogLevel.Information, Message = "The stream ended: {Reason}")]
    public static partial void StreamEnded(this ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "The console disconnected: {Reason}")]
    public static partial void Disconnected(this ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "The connection was cancelled")]
    public static partial void Cancelled(this ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The connection failed")]
    public static partial void ConnectionFailed(this ILogger logger, Exception error);

    [LoggerMessage(Level = LogLevel.Information, Message = "Asked the console to go to rest mode")]
    public static partial void SentToRest(this ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not ask the console to go to rest mode")]
    public static partial void RestFailed(this ILogger logger, Exception error);

    [LoggerMessage(Level = LogLevel.Information, Message = "Reconnecting once after the connection was lost")]
    public static partial void Reconnecting(this ILogger logger);

    /// <summary>Formats stream profiles only when the line is written.</summary>
    public readonly record struct ProfileList(IReadOnlyList<Protocol.Av.VideoStreamProfile> Profiles)
    {
        public override string ToString() => string.Join(", ", Profiles.Select(p => $"{p.Width}x{p.Height}"));
    }
}
