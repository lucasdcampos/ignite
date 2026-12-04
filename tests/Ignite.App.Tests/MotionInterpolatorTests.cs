using System.Diagnostics;
using Ignite.App.Video;
using Ignite.Media;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Xunit.Abstractions;

namespace Ignite.App.Tests;

/// <summary>
/// Moves a synthetic textured picture by a known amount and checks that the interpolated
/// picture shows it halfway, with a static overlay (like a game's HUD) left in place.
/// </summary>
public sealed class MotionInterpolatorTests(ITestOutputHelper output)
{
    private const int Width = 640;
    private const int Height = 360;
    private static readonly (int X, int Y, int Width, int Height) Hud = (40, 280, 160, 48);

    [Theory]
    [InlineData(24, -10, VideoPixelFormat.Nv12)]
    [InlineData(-7, 5, VideoPixelFormat.Nv12)]
    [InlineData(100, 30, VideoPixelFormat.Nv12)]
    [InlineData(0, 0, VideoPixelFormat.Nv12)]
    [InlineData(24, -10, VideoPixelFormat.Yuv420P)]
    [InlineData(24, -10, VideoPixelFormat.P010)]
    public void MovingPictureIsShownHalfwayAndTheOverlayStays(int dx, int dy, VideoPixelFormat format)
    {
        if (!TryCreateDevice(out var device))
        {
            output.WriteLine("No Direct3D 11 device; interpolation not exercised.");
            return;
        }

        using (device)
        {
            var clock = Stopwatch.StartNew();
            using var interpolator = MotionInterpolator.TryCreate(device);
            Assert.NotNull(interpolator);
            output.WriteLine($"Shaders compiled in {clock.ElapsedMilliseconds} ms");

            var texture = new Texture(seed: 7);
            Upload(interpolator, texture, 0, 0, format);
            Assert.False(interpolator.HasPair);
            Upload(interpolator, texture, dx, dy, format);
            Assert.True(interpolator.HasPair);
            interpolator.Interpolate();

            var luma = ReadLuma(device, interpolator, interpolator.Output);
            var margin = (Math.Max(Math.Abs(dx), Math.Abs(dy)) / 2) + 24;
            double motionError = 0, blendError = 0, hudError = 0;
            int motionCount = 0, hudCount = 0;
            for (var y = margin; y < Height - margin; y++)
            {
                for (var x = margin; x < Width - margin; x++)
                {
                    if (InHud(x, y, 16))
                        continue;
                    var actual = luma[(y * Width) + x];
                    motionError += Math.Abs(actual - texture.Luma(x - (dx / 2.0), y - (dy / 2.0)));
                    blendError += Math.Abs(((texture.Luma(x, y) + texture.Luma(x - dx, y - dy)) / 2) - texture.Luma(x - (dx / 2.0), y - (dy / 2.0)));
                    motionCount++;
                }
            }

            for (var y = Hud.Y; y < Hud.Y + Hud.Height; y++)
            {
                for (var x = Hud.X; x < Hud.X + Hud.Width; x++)
                {
                    hudError += Math.Abs(luma[(y * Width) + x] - HudLuma(x, y));
                    hudCount++;
                }
            }

            motionError /= motionCount;
            blendError /= motionCount;
            hudError /= hudCount;
            output.WriteLine($"Mean error: interpolated {motionError:0.00}, plain blend {blendError:0.00}, overlay {hudError:0.00} (8-bit levels)");

            Assert.True(motionError < 3, $"Interpolated picture is off by {motionError:0.00} levels on average.");
            if (dx != 0 || dy != 0)
                Assert.True(motionError < blendError / 4, "Interpolation is not much better than blending.");
            Assert.True(hudError < 3, $"The static overlay moved: off by {hudError:0.00} levels on average.");
        }
    }

    [Fact]
    public void SizeChangeStartsOver()
    {
        if (!TryCreateDevice(out var device))
            return;
        using (device)
        {
            using var interpolator = MotionInterpolator.TryCreate(device)!;
            var texture = new Texture(seed: 3);
            Upload(interpolator, texture, 0, 0, VideoPixelFormat.Nv12);
            Upload(interpolator, texture, 4, 0, VideoPixelFormat.Nv12);
            Assert.True(interpolator.HasPair);

            Upload(interpolator, texture, 0, 0, VideoPixelFormat.P010);
            Assert.False(interpolator.HasPair);
            Assert.Equal(VideoPixelFormat.P010, interpolator.Format);
        }
    }

    [Fact]
    public unsafe void DecoderPictureIsTakenFromItsTextureArraySlice()
    {
        if (!TryCreateDevice(out var device))
            return;
        using (device)
        {
            using var interpolator = MotionInterpolator.TryCreate(device)!;
            var texture = new Texture(seed: 5);
            Upload(interpolator, texture, 3, 2, VideoPixelFormat.Nv12);
            var uploaded = ReadLuma(device, interpolator, interpolator.Latest);

            // Like a hardware decoder's surfaces: an array whose height is padded past the picture.
            using var array = device.CreateTexture2D(new Texture2DDescription(
                Vortice.DXGI.Format.NV12, Width, Height + 8, 3, 1, BindFlags.Decoder));
            using var staging = device.CreateTexture2D(new Texture2DDescription(
                Vortice.DXGI.Format.NV12, Width, Height + 8, 1, 1, BindFlags.None, ResourceUsage.Staging, CpuAccessFlags.Write));
            // The device's shared immediate context: disposing it would break it for the interpolator.
            var context = device.ImmediateContext;
            var mapped = context.Map(staging, 0, MapMode.Write);
            for (var y = 0; y < Height; y++)
            {
                var row = (byte*)mapped.DataPointer + (y * mapped.RowPitch);
                for (var x = 0; x < Width; x++)
                    row[x] = (byte)uploaded[(y * Width) + x];
            }

            context.Unmap(staging, 0);
            context.CopySubresourceRegion(array, 1, 0, 0, 0, staging, 0);

            interpolator.Push(array, 1, Width, Height, VideoPixelFormat.Nv12);
            Assert.True(interpolator.HasPair);
            Assert.Equal(uploaded, ReadLuma(device, interpolator, interpolator.Latest));
        }
    }

    private static bool TryCreateDevice(out ID3D11Device device)
    {
        device = null!;
        if (!OperatingSystem.IsWindows())
            return false;
        foreach (var driver in new[] { DriverType.Hardware, DriverType.Warp })
        {
            if (D3D11.D3D11CreateDevice(null, driver, DeviceCreationFlags.None, [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0], out var created).Success)
            {
                device = created!;
                return true;
            }
        }

        return false;
    }

    private static bool InHud(int x, int y, int margin) =>
        x >= Hud.X - margin && x < Hud.X + Hud.Width + margin && y >= Hud.Y - margin && y < Hud.Y + Hud.Height + margin;

    // Thin bright stripes on dark, like text.
    private static double HudLuma(int x, int y) => (x / 3 + y / 6) % 2 == 0 ? 220 : 30;

    /// <summary>Uploads the texture moved by (dx, dy), with the overlay drawn on top where it always is.</summary>
    private static void Upload(MotionInterpolator interpolator, Texture texture, int dx, int dy, VideoPixelFormat format)
    {
        var chromaWidth = Width / 2;
        var chromaHeight = Height / 2;
        var luma = new double[Width * Height];
        for (var y = 0; y < Height; y++)
            for (var x = 0; x < Width; x++)
                luma[(y * Width) + x] = InHud(x, y, 0) ? HudLuma(x, y) : texture.Luma(x - dx, y - dy);

        var u = new double[chromaWidth * chromaHeight];
        var v = new double[chromaWidth * chromaHeight];
        for (var y = 0; y < chromaHeight; y++)
        {
            for (var x = 0; x < chromaWidth; x++)
            {
                var hud = InHud(x * 2, y * 2, 0);
                u[(y * chromaWidth) + x] = hud ? 128 : texture.ChromaU(x - (dx / 2.0), y - (dy / 2.0));
                v[(y * chromaWidth) + x] = hud ? 128 : texture.ChromaV(x - (dx / 2.0), y - (dy / 2.0));
            }
        }

        byte[] data;
        List<(int Offset, int Stride)> planes;
        switch (format)
        {
            case VideoPixelFormat.P010:
                data = new byte[(Width * Height * 2) + (chromaWidth * chromaHeight * 4)];
                for (var i = 0; i < luma.Length; i++)
                    Write16(data, i * 2, luma[i]);
                for (var i = 0; i < u.Length; i++)
                {
                    Write16(data, (Width * Height * 2) + (i * 4), u[i]);
                    Write16(data, (Width * Height * 2) + (i * 4) + 2, v[i]);
                }

                planes = [(0, Width * 2), (Width * Height * 2, Width * 2)];
                break;
            case VideoPixelFormat.Yuv420P:
                data = new byte[(Width * Height) + (2 * chromaWidth * chromaHeight)];
                for (var i = 0; i < luma.Length; i++)
                    data[i] = (byte)Math.Round(luma[i]);
                for (var i = 0; i < u.Length; i++)
                {
                    data[(Width * Height) + i] = (byte)Math.Round(u[i]);
                    data[(Width * Height) + u.Length + i] = (byte)Math.Round(v[i]);
                }

                planes = [(0, Width), (Width * Height, chromaWidth), ((Width * Height) + u.Length, chromaWidth)];
                break;
            default:
                data = new byte[(Width * Height) + (chromaWidth * chromaHeight * 2)];
                for (var i = 0; i < luma.Length; i++)
                    data[i] = (byte)Math.Round(luma[i]);
                for (var i = 0; i < u.Length; i++)
                {
                    data[(Width * Height) + (i * 2)] = (byte)Math.Round(u[i]);
                    data[(Width * Height) + (i * 2) + 1] = (byte)Math.Round(v[i]);
                }

                planes = [(0, Width), (Width * Height, Width)];
                break;
        }

        interpolator.Upload(data, planes, Width, Height, format);
    }

    // 10 bits in the high bits of a little-endian 16-bit word.
    private static void Write16(byte[] data, int offset, double level8)
    {
        var word = (ushort)((int)Math.Round(level8 * 4) << 6);
        data[offset] = (byte)word;
        data[offset + 1] = (byte)(word >> 8);
    }

    /// <summary>Reads a picture's luma back as 8-bit levels.</summary>
    private static unsafe double[] ReadLuma(ID3D11Device device, MotionInterpolator interpolator, ID3D11Texture2D picture)
    {
        var description = picture.Description;
        using var staging = device.CreateTexture2D(description with
        {
            BindFlags = BindFlags.None,
            Usage = ResourceUsage.Staging,
            CPUAccessFlags = CpuAccessFlags.Read,
        });
        var context = device.ImmediateContext;
        context.CopyResource(staging, picture);
        var mapped = context.Map(staging, 0, MapMode.Read);
        try
        {
            var p010 = interpolator.Format == VideoPixelFormat.P010;
            var result = new double[Width * Height];
            for (var y = 0; y < Height; y++)
            {
                var row = (byte*)mapped.DataPointer + (y * mapped.RowPitch);
                for (var x = 0; x < Width; x++)
                    result[(y * Width) + x] = p010 ? ((ushort*)row)[x] / 256.0 : row[x];
            }

            return result;
        }
        finally
        {
            context.Unmap(staging, 0);
        }
    }

    /// <summary>
    /// Smooth random texture (value noise in three octaves) that can be sampled between pixels,
    /// so a picture moved by half a pixel has an exact expected value.
    /// </summary>
    private sealed class Texture
    {
        private const int GridSize = 64;
        private readonly double[][] _grids;

        public Texture(int seed)
        {
            var random = new Random(seed);
            _grids = new double[5][];
            for (var g = 0; g < _grids.Length; g++)
            {
                _grids[g] = new double[GridSize * GridSize];
                for (var i = 0; i < _grids[g].Length; i++)
                    _grids[g][i] = random.NextDouble();
            }
        }

        public double Luma(double x, double y) =>
            16 + (219 * ((0.5 * Noise(0, x / 32, y / 32)) + (0.3 * Noise(1, x / 9, y / 9)) + (0.2 * Noise(2, x / 3.5, y / 3.5))));

        public double ChromaU(double x, double y) => 64 + (128 * Noise(3, x / 20, y / 20));

        public double ChromaV(double x, double y) => 64 + (128 * Noise(4, x / 20, y / 20));

        private double Noise(int grid, double x, double y)
        {
            var x0 = (int)Math.Floor(x);
            var y0 = (int)Math.Floor(y);
            var tx = Smooth(x - x0);
            var ty = Smooth(y - y0);
            double At(int gx, int gy) => _grids[grid][(((gy % GridSize) + GridSize) % GridSize * GridSize) + (((gx % GridSize) + GridSize) % GridSize)];
            var top = At(x0, y0) + ((At(x0 + 1, y0) - At(x0, y0)) * tx);
            var bottom = At(x0, y0 + 1) + ((At(x0 + 1, y0 + 1) - At(x0, y0 + 1)) * tx);
            return top + ((bottom - top) * ty);
        }

        private static double Smooth(double t) => t * t * (3 - (2 * t));
    }
}
