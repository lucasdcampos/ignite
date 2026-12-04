using System.Threading.Channels;
using Ignite.App.Video;
using Ignite.Media;

namespace Ignite.App.Streaming;

/// <summary>
/// Decodes a stream's frames and hands the pictures to the presenter, on a thread of its own or,
/// when the decoder shares the renderer's single-threaded Direct3D 11 device, on the render
/// thread (docs/architecture.md#threading-model). Only the newest frames are kept when decoding
/// falls behind.
/// </summary>
internal sealed class VideoPipeline : IDisposable
{
    private const int QueuedFrames = 8;

    private readonly VideoPresenter _presenter;
    private readonly VideoCodecKind _codec;
    private readonly bool _onRenderThread;
    private readonly Channel<(ReadOnlyMemory<byte> Frame, ReadOnlyMemory<byte>? Header)> _frames =
        Channel.CreateBounded<(ReadOnlyMemory<byte>, ReadOnlyMemory<byte>?)>(
            new BoundedChannelOptions(QueuedFrames) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
    private readonly CancellationTokenSource _stop = new();
    private readonly Task? _loop;
    private VideoDecoder? _decoder;

    public VideoPipeline(VideoPresenter presenter, VideoCodecKind codec, bool hardwareDecoding)
    {
        _presenter = presenter;
        _codec = codec;
        _onRenderThread = hardwareDecoding && presenter.SharedDevice != 0;
        if (_onRenderThread)
            return;
        _decoder = new VideoDecoder(codec, new VideoDecoderOptions(hardwareDecoding ? HardwareAcceleration.Auto : HardwareAcceleration.None));
        _loop = Task.Factory.StartNew(DecodeLoop, TaskCreationOptions.LongRunning);
    }

    public string Description => _decoder switch
    {
        null => "starting",
        { KeepsFramesOnGpu: true } => $"{_decoder.HardwareDevice} (zero-copy)",
        { HardwareDevice: { } device } => $"{device} (copy-back)",
        _ => "software",
    };

    /// <summary>Queues a frame; its memory is kept until decoded.</summary>
    public void Enqueue(ReadOnlyMemory<byte> frame, ReadOnlyMemory<byte>? streamHeader) => _frames.Writer.TryWrite((frame, streamHeader));

    /// <summary>Called by the render loop: decodes queued frames when they stay on the GPU.</summary>
    public void DecodePending()
    {
        if (!_onRenderThread || _stop.IsCancellationRequested)
            return;
        _decoder ??= new VideoDecoder(_codec, new VideoDecoderOptions(HardwareAcceleration.Auto, _presenter.SharedDevice));
        while (_frames.Reader.TryRead(out var item))
            Decode(_decoder, item);
    }

    /// <summary>Stops decoding; safe from any thread.</summary>
    public async Task StopAsync()
    {
        await _stop.CancelAsync();
        _frames.Writer.TryComplete();
        if (_loop is not null)
            await _loop;
    }

    /// <summary>Frees the decoder. Call on the render thread after <see cref="StopAsync"/>, since the decoder may share its device.</summary>
    public void Dispose()
    {
        _decoder?.Dispose();
        _stop.Dispose();
    }

    private void DecodeLoop()
    {
        var reader = _frames.Reader;
        while (!_stop.IsCancellationRequested)
        {
            if (reader.TryRead(out var item))
            {
                Decode(_decoder!, item);
                continue;
            }

            try
            {
                if (!reader.WaitToReadAsync(_stop.Token).AsTask().GetAwaiter().GetResult())
                    return;
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    // A stream header comes only with the first frame of a profile, so joining them is rare.
    private void Decode(VideoDecoder decoder, (ReadOnlyMemory<byte> Frame, ReadOnlyMemory<byte>? Header) item)
    {
        if (item.Header is { } header)
            decoder.Decode([.. header.Span, .. item.Frame.Span], _presenter);
        else
            decoder.Decode(item.Frame.Span, _presenter);
    }
}
