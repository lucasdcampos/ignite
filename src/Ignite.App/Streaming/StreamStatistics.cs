using Ignite.App.Video;

namespace Ignite.App.Streaming;

internal enum ConnectionQuality
{
    Unknown,
    Good,
    Fair,
    Poor,
}

/// <param name="ShownFps">Pictures shown per second, interpolated ones included.</param>
/// <param name="PacketLossPercent">Video packets lost during the last second, or null when unknown (watching).</param>
/// <param name="FramesLost">Video frames that could not be rebuilt since the stream started.</param>
internal sealed record StreamStatistics(
    double Fps,
    double VideoMbps,
    long FecRecoveries,
    string? Decoder,
    int Width,
    int Height,
    int? RttMs,
    SmoothMotionState SmoothMotion = SmoothMotionState.Off,
    double ShownFps = 0,
    double? PacketLossPercent = null,
    int FramesLost = 0)
{
    // Round trips seen at home are a few ms and over the internet tens of ms; past these limits input feels late.
    private const int FairRttMs = 40;
    private const int PoorRttMs = 100;
    private const double FairLossPercent = 2;
    private const double PoorLossPercent = 10;

    /// <summary>How the connection is doing, from the latency and the packet loss of the last second.</summary>
    public ConnectionQuality Quality => (RttMs, PacketLossPercent) switch
    {
        (null, null) => ConnectionQuality.Unknown,
        _ when RttMs > PoorRttMs || PacketLossPercent >= PoorLossPercent => ConnectionQuality.Poor,
        _ when RttMs > FairRttMs || PacketLossPercent >= FairLossPercent => ConnectionQuality.Fair,
        _ => ConnectionQuality.Good,
    };
}

/// <summary>Counts what a stream delivers and turns it into per-second figures about once a second.</summary>
internal sealed class StreamStatisticsSampler
{
    private readonly TimeProvider _time;
    private long _lastSample;
    private long _videoBytes;
    private long _fecRecoveries;
    private long _framesAtLastSample;
    private long _interpolatedAtLastSample;
    private long _bytesAtLastSample;
    private (long Received, long Lost) _packetsAtLastSample;
    private StreamStatistics? _latest;

    public StreamStatisticsSampler(TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
        _lastSample = _time.GetTimestamp();
    }

    /// <summary>Called from the receive thread for every video frame.</summary>
    public void RecordFrame(int bytes, bool recoveredWithFec)
    {
        Interlocked.Add(ref _videoBytes, bytes);
        if (recoveredWithFec)
            Interlocked.Increment(ref _fecRecoveries);
    }

    /// <summary>The latest figures, recomputed when a second has passed.</summary>
    /// <param name="packets">Video packets received and lost since the stream started, when known.</param>
    public StreamStatistics? Sample(VideoPresenter presenter, string? decoder, int? rttMs, (long Received, long Lost)? packets = null, int framesLost = 0)
    {
        var elapsed = _time.GetElapsedTime(_lastSample).TotalSeconds;
        if (elapsed < 1)
            return _latest;

        var frames = presenter.FramesPresented;
        var interpolated = presenter.FramesInterpolated;
        var bytes = Interlocked.Read(ref _videoBytes);
        var (width, height) = presenter.VideoSize;
        _latest = new StreamStatistics(
            (frames - _framesAtLastSample) / elapsed,
            (bytes - _bytesAtLastSample) * 8 / elapsed / 1_000_000,
            Interlocked.Read(ref _fecRecoveries),
            decoder,
            width,
            height,
            rttMs,
            presenter.SmoothMotionState,
            (frames + interpolated - _framesAtLastSample - _interpolatedAtLastSample) / elapsed,
            packets is { } now ? LossPercent(now) : null,
            framesLost);
        _framesAtLastSample = frames;
        _interpolatedAtLastSample = interpolated;
        _bytesAtLastSample = bytes;
        _lastSample = _time.GetTimestamp();
        return _latest;
    }

    private double LossPercent((long Received, long Lost) now)
    {
        var received = now.Received - _packetsAtLastSample.Received;
        var lost = now.Lost - _packetsAtLastSample.Lost;
        _packetsAtLastSample = now;
        return received + lost == 0 ? 0 : 100.0 * lost / (received + lost);
    }
}
