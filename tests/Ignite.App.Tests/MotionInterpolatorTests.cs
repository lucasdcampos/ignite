using System.Diagnostics;
using Ignite.App.Video;
using Ignite.Media;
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
        if (!GpuPictures.TryCreateDevice(out var device))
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

            using var uploader = new PictureUploader(device);
            var texture = new Texture(seed: 7);
            Upload(interpolator, uploader, texture, 0, 0, format);
            Assert.False(interpolator.HasPair);
            Upload(interpolator, uploader, texture, dx, dy, format);
            Assert.True(interpolator.HasPair);
            interpolator.Interpolate();

            var luma = GpuPictures.Read(device, interpolator.Output, Width, Height).Luma;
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
        if (!GpuPictures.TryCreateDevice(out var device))
            return;
        using (device)
        {
            using var interpolator = MotionInterpolator.TryCreate(device)!;
            using var uploader = new PictureUploader(device);
            var texture = new Texture(seed: 3);
            Upload(interpolator, uploader, texture, 0, 0, VideoPixelFormat.Nv12);
            Upload(interpolator, uploader, texture, 4, 0, VideoPixelFormat.Nv12);
            Assert.True(interpolator.HasPair);

            Upload(interpolator, uploader, texture, 0, 0, VideoPixelFormat.P010);
            Assert.False(interpolator.HasPair);
            Assert.Equal(VideoPixelFormat.P010, interpolator.Format);
        }
    }

    [Fact]
    public unsafe void DecoderPictureIsTakenFromItsTextureArraySlice()
    {
        if (!GpuPictures.TryCreateDevice(out var device, requireVideoDecoder: true))
        {
            output.WriteLine("No hardware D3D11 video decoder; decoder texture arrays not exercised.");
            return;
        }
        using (device)
        {
            using var interpolator = MotionInterpolator.TryCreate(device)!;
            using var uploader = new PictureUploader(device);
            var texture = new Texture(seed: 5);
            Upload(interpolator, uploader, texture, 3, 2, VideoPixelFormat.Nv12);
            var uploaded = GpuPictures.Read(device, interpolator.Latest, Width, Height).Luma;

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
            Assert.Equal(uploaded, GpuPictures.Read(device, interpolator.Latest, Width, Height).Luma);
        }
    }

    private static bool InHud(int x, int y, int margin) =>
        x >= Hud.X - margin && x < Hud.X + Hud.Width + margin && y >= Hud.Y - margin && y < Hud.Y + Hud.Height + margin;

    // Thin bright stripes on dark, like text.
    private static double HudLuma(int x, int y) => (x / 3 + y / 6) % 2 == 0 ? 220 : 30;

    /// <summary>Uploads the texture moved by (dx, dy), with the overlay drawn on top where it always is.</summary>
    private static void Upload(MotionInterpolator interpolator, PictureUploader uploader, Texture texture, int dx, int dy, VideoPixelFormat format)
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

        var (data, planes) = GpuPictures.Build(luma, u, v, Width, Height, format);
        var picture = uploader.Upload(data, planes, Width, Height, format);
        interpolator.Push(picture, 0, Width, Height, uploader.Format);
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
