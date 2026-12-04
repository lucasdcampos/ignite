using Ignite.Media;
using Vortice.Direct3D11;

namespace Ignite.App.Video;

/// <summary>
/// Puts pictures decoded in system memory on the GPU as NV12 or P010, so the GPU filters can
/// work on them. Planar 4:2:0 is interleaved into NV12 on the way. Must run on the render thread.
/// </summary>
internal sealed unsafe class PictureUploader(ID3D11Device device) : IDisposable
{
    // Vortice hands out one shared wrapper of the immediate context per device, so it is left to
    // the device's owner to dispose.
    private readonly ID3D11DeviceContext _context = device.ImmediateContext;
    private ID3D11Texture2D? _texture;
    private (int Width, int Height, VideoPixelFormat Format) _shape;

    /// <summary>Format of the uploaded texture: NV12 or P010.</summary>
    public VideoPixelFormat Format => _shape.Format;

    /// <param name="planes">Y and UV for NV12 and P010; Y, U and V for <see cref="VideoPixelFormat.Yuv420P"/>.</param>
    /// <returns>A texture that holds the picture until the next upload.</returns>
    public ID3D11Texture2D Upload(ReadOnlySpan<byte> data, IReadOnlyList<(int Offset, int Stride)> planes, int width, int height, VideoPixelFormat format)
    {
        var texture = Allocate(width, height, PlanarTexture.StoredFormat(format));
        var mapped = _context.Map(texture, 0, MapMode.WriteDiscard);
        try
        {
            var bytesPerSample = Format == VideoPixelFormat.P010 ? 2 : 1;
            var rowBytes = width * bytesPerSample;
            var pitch = (int)mapped.RowPitch;
            var destination = new Span<byte>((void*)mapped.DataPointer, pitch * (height + (height / 2)));
            CopyRows(data, planes[0], destination, pitch, rowBytes, height);
            var chroma = destination[(pitch * height)..];
            if (format == VideoPixelFormat.Yuv420P)
                InterleaveChroma(data, planes[1], planes[2], chroma, pitch, width / 2, height / 2);
            else
                CopyRows(data, planes[1], chroma, pitch, rowBytes, height / 2);
        }
        finally
        {
            _context.Unmap(texture, 0);
        }

        return texture;
    }

    public void Dispose() => _texture?.Dispose();

    private ID3D11Texture2D Allocate(int width, int height, VideoPixelFormat format)
    {
        if (_texture is not null && _shape == (width, height, format))
            return _texture;

        _texture?.Dispose();
        var textureFormat = format == VideoPixelFormat.P010 ? Vortice.DXGI.Format.P010 : Vortice.DXGI.Format.NV12;
        _texture = device.CreateTexture2D(new Texture2DDescription(
            textureFormat, (uint)width, (uint)height, 1, 1, BindFlags.ShaderResource, ResourceUsage.Dynamic, CpuAccessFlags.Write));
        _shape = (width, height, format);
        return _texture;
    }

    private static void CopyRows(ReadOnlySpan<byte> data, (int Offset, int Stride) plane, Span<byte> destination, int pitch, int rowBytes, int rows)
    {
        for (var y = 0; y < rows; y++)
            data.Slice(plane.Offset + (y * plane.Stride), rowBytes).CopyTo(destination.Slice(y * pitch, rowBytes));
    }

    private static void InterleaveChroma(ReadOnlySpan<byte> data, (int Offset, int Stride) u, (int Offset, int Stride) v, Span<byte> destination, int pitch, int width, int rows)
    {
        for (var y = 0; y < rows; y++)
        {
            var uRow = data.Slice(u.Offset + (y * u.Stride), width);
            var vRow = data.Slice(v.Offset + (y * v.Stride), width);
            var row = destination.Slice(y * pitch, width * 2);
            for (var x = 0; x < width; x++)
            {
                row[2 * x] = uRow[x];
                row[(2 * x) + 1] = vRow[x];
            }
        }
    }
}
