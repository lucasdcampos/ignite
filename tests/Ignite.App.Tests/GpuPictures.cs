using Ignite.Media;
using Vortice.Direct3D;
using Vortice.Direct3D11;

namespace Ignite.App.Tests;

/// <summary>Builds pictures in memory and reads GPU pictures back, for the GPU filter tests.</summary>
internal static class GpuPictures
{
    public static bool TryCreateDevice(out ID3D11Device device, bool requireVideoDecoder = false)
    {
        device = null!;
        if (!OperatingSystem.IsWindows())
            return false;
        foreach (var driver in requireVideoDecoder ? new[] { DriverType.Hardware } : new[] { DriverType.Hardware, DriverType.Warp })
        {
            var flags = requireVideoDecoder ? DeviceCreationFlags.VideoSupport : DeviceCreationFlags.None;
            if (D3D11.D3D11CreateDevice(null, driver, flags, [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0], out var created).Success)
            {
                if (requireVideoDecoder)
                {
                    using var video = created!.QueryInterfaceOrNull<ID3D11VideoDevice>();
                    if (video is null || video.VideoDecoderProfileCount == 0)
                    {
                        created.Dispose();
                        continue;
                    }
                }

                device = created!;
                return true;
            }
        }

        return false;
    }

    /// <summary>Lays out a picture given in 8-bit levels the way the decoder hands it over.</summary>
    /// <param name="u">Quarter-resolution chroma, like <paramref name="v"/>.</param>
    public static (byte[] Data, List<(int Offset, int Stride)> Planes) Build(double[] luma, double[] u, double[] v, int width, int height, VideoPixelFormat format)
    {
        var lumaSize = width * height;
        switch (format)
        {
            case VideoPixelFormat.P010:
            {
                var data = new byte[(lumaSize * 2) + (u.Length * 4)];
                for (var i = 0; i < luma.Length; i++)
                    Write16(data, i * 2, luma[i]);
                for (var i = 0; i < u.Length; i++)
                {
                    Write16(data, (lumaSize * 2) + (i * 4), u[i]);
                    Write16(data, (lumaSize * 2) + (i * 4) + 2, v[i]);
                }

                return (data, [(0, width * 2), (lumaSize * 2, width * 2)]);
            }

            case VideoPixelFormat.Yuv420P:
            {
                var data = new byte[lumaSize + (2 * u.Length)];
                for (var i = 0; i < luma.Length; i++)
                    data[i] = (byte)Math.Round(luma[i]);
                for (var i = 0; i < u.Length; i++)
                {
                    data[lumaSize + i] = (byte)Math.Round(u[i]);
                    data[lumaSize + u.Length + i] = (byte)Math.Round(v[i]);
                }

                return (data, [(0, width), (lumaSize, width / 2), (lumaSize + u.Length, width / 2)]);
            }

            default:
            {
                var data = new byte[lumaSize + (u.Length * 2)];
                for (var i = 0; i < luma.Length; i++)
                    data[i] = (byte)Math.Round(luma[i]);
                for (var i = 0; i < u.Length; i++)
                {
                    data[lumaSize + (i * 2)] = (byte)Math.Round(u[i]);
                    data[lumaSize + (i * 2) + 1] = (byte)Math.Round(v[i]);
                }

                return (data, [(0, width), (lumaSize, width)]);
            }
        }
    }

    /// <summary>Reads an NV12 or P010 picture back as 8-bit levels; chroma is interleaved U and V.</summary>
    public static unsafe (double[] Luma, double[] Chroma) Read(ID3D11Device device, ID3D11Texture2D picture, int width, int height)
    {
        var description = picture.Description;
        var p010 = description.Format == Vortice.DXGI.Format.P010;
        using var staging = device.CreateTexture2D(description with
        {
            BindFlags = BindFlags.None,
            Usage = ResourceUsage.Staging,
            CPUAccessFlags = CpuAccessFlags.Read,
            ArraySize = 1,
        });
        // The device's shared immediate context: disposing it would break it for the code under test.
        var context = device.ImmediateContext;
        context.CopySubresourceRegion(staging, 0, 0, 0, 0, picture, 0);
        var mapped = context.Map(staging, 0, MapMode.Read);
        try
        {
            var luma = new double[width * height];
            var chroma = new double[width * height / 2];
            var rows = (byte*)mapped.DataPointer;
            var chromaRows = rows + (mapped.RowPitch * description.Height);
            for (var y = 0; y < height; y++)
                ReadRow(rows + (y * mapped.RowPitch), luma.AsSpan(y * width, width), p010);
            for (var y = 0; y < height / 2; y++)
                ReadRow(chromaRows + (y * mapped.RowPitch), chroma.AsSpan(y * width, width), p010);
            return (luma, chroma);
        }
        finally
        {
            context.Unmap(staging, 0);
        }
    }

    private static unsafe void ReadRow(byte* row, Span<double> destination, bool p010)
    {
        for (var x = 0; x < destination.Length; x++)
            destination[x] = p010 ? ((ushort*)row)[x] / 256.0 : row[x];
    }

    // 10 bits in the high bits of a little-endian 16-bit word.
    private static void Write16(byte[] data, int offset, double level8)
    {
        var word = (ushort)((int)Math.Round(level8 * 4) << 6);
        data[offset] = (byte)word;
        data[offset + 1] = (byte)(word >> 8);
    }
}
