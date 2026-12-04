using System.Diagnostics;
using Ignite.App.Video;

namespace Ignite.App.Streaming;

/// <param name="ShownFps">Pictures shown per second, interpolated ones included.</param>
internal sealed record StreamStatistics(
    double Fps,
    double VideoMbps,
    long FecRecoveries,
    string? Decoder,
    int Width,
    int Height,
    int? RttMs,
    SmoothMotionState SmoothMotion = SmoothMotionState.Off,
    double ShownFps = 0);

/// <summary>Counts what a stream delivers and turns it into per-second figures about once a second.</summary>
internal sealed class StreamStatisticsSampler
{
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private long _videoBytes;
    private long _fecRecoveries;
    private long _framesAtLastSample;
    private long _interpolatedAtLastSample;
    private long _bytesAtLastSample;
    private StreamStatistics? _latest;

    /// <summary>Called from the receive thread for every video frame.</summary>
    public void RecordFrame(int bytes, bool recoveredWithFec)
    {
        Interlocked.Add(ref _videoBytes, bytes);
        if (recoveredWithFec)
            Interlocked.Increment(ref _fecRecoveries);
    }

    /// <summary>The latest figures, recomputed when a second has passed.</summary>
    public StreamStatistics? Sample(VideoPresenter presenter, string? decoder, int? rttMs)
    {
        var elapsed = _clock.Elapsed.TotalSeconds;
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
            (frames + interpolated - _framesAtLastSample - _interpolatedAtLastSample) / elapsed);
        _framesAtLastSample = frames;
        _interpolatedAtLastSample = interpolated;
        _bytesAtLastSample = bytes;
        _clock.Restart();
        return _latest;
    }
}
