using Ignite.App.Video;
using Ignite.Core.Settings;
using Ignite.Media;
using Vortice.Direct3D11;
using Xunit.Abstractions;

namespace Ignite.App.Tests;

/// <summary>Sharpens soft edges and fine texture, changes saturation, and checks what changed.</summary>
public sealed class PictureEnhancerTests(ITestOutputHelper output)
{
    private const int Width = 640;
    private const int Height = 360;
    private const int EdgeStart = 316;
    private const int EdgeWidth = 4;
    // Overshoot past the 3x3 range the shader allows: a quarter of the range, at most about 5 levels.
    private const double OvershootShare = 0.25;
    private const double MaxOvershoot = 0.02 * 255;
    private const double Dark = 40;
    private const double Bright = 200;

    [Theory]
    [InlineData(VideoPixelFormat.Nv12)]
    [InlineData(VideoPixelFormat.Yuv420P)]
    [InlineData(VideoPixelFormat.P010)]
    public void SoftEdgeGetsSteeperWithoutHalos(VideoPixelFormat format)
    {
        if (!GpuPictures.TryCreateDevice(out var device))
        {
            output.WriteLine("No Direct3D 11 device; sharpening not exercised.");
            return;
        }

        using (device)
        {
            using var enhancer = PictureEnhancer.TryCreate(device);
            Assert.NotNull(enhancer);
            using var uploader = new PictureUploader(device);
            var (input, result) = Enhance(device, enhancer, uploader, Picture(), format, Sharpness.High);

            var before = SteepestStep(input.Luma);
            var after = SteepestStep(result.Luma);
            output.WriteLine($"Steepest step across the edge: {before:0.0} before, {after:0.0} after (8-bit levels)");
            Assert.True(after > before * 1.3, "The edge did not get steeper.");

            // Each pixel stays close to the range of its neighbourhood (no visible halos), and flat areas stay as they were.
            const double tolerance = 0.5;
            for (var y = 0; y < Height; y++)
            {
                for (var x = 0; x < Width; x++)
                {
                    var (lowest, highest) = NeighbourhoodRange(input.Luma, x, y);
                    var slack = Math.Min(OvershootShare * (highest - lowest), MaxOvershoot) + tolerance;
                    var value = result.Luma[(y * Width) + x];
                    Assert.InRange(value, lowest - slack, highest + slack);
                    if (x < EdgeStart - 3 || x > EdgeStart + EdgeWidth + 3)
                        Assert.Equal(input.Luma[(y * Width) + x], value, tolerance);
                }
            }

            Assert.Equal(input.Chroma, result.Chroma);
        }
    }

    [Fact]
    public void FineTextureGetsMoreContrast()
    {
        if (!GpuPictures.TryCreateDevice(out var device))
            return;
        using (device)
        {
            using var enhancer = PictureEnhancer.TryCreate(device)!;
            using var uploader = new PictureUploader(device);
            var (luma, u, v) = Picture();
            for (var i = 0; i < luma.Length; i++)
                luma[i] = 128 + (20 * Math.Sin(2 * Math.PI * (i % Width) / 5.0));

            var (input, result) = Enhance(device, enhancer, uploader, (luma, u, v), VideoPixelFormat.Nv12, Sharpness.Medium);

            var before = Amplitude(input.Luma);
            var after = Amplitude(result.Luma);
            output.WriteLine($"Texture amplitude: {before:0.0} before, {after:0.0} after (8-bit levels)");
            Assert.InRange(after, before * 1.15, before + MaxOvershoot + 1);
        }
    }

    [Theory]
    [InlineData(VideoPixelFormat.Nv12)]
    [InlineData(VideoPixelFormat.P010)]
    public void SaturationScalesChromaAroundGreyWithinTheLimitedRange(VideoPixelFormat format)
    {
        if (!GpuPictures.TryCreateDevice(out var device))
            return;
        using (device)
        {
            using var enhancer = PictureEnhancer.TryCreate(device)!;
            using var uploader = new PictureUploader(device);
            var (luma, u, v) = Picture();
            // Grey, a mild color, and colors near the ends of the range.
            double[] samples = [128, 100, 150, 20, 236];
            for (var i = 0; i < u.Length; i++)
            {
                u[i] = samples[i % samples.Length];
                v[i] = samples[(i + 2) % samples.Length];
            }

            var (input, result) = Enhance(device, enhancer, uploader, (luma, u, v), format, new Enhancement(0, 1.5f));

            Assert.Equal(input.Luma, result.Luma);
            for (var i = 0; i < input.Chroma.Length; i++)
            {
                var expected = Math.Clamp(128 + (1.5 * (input.Chroma[i] - 128)), 16, 240);
                Assert.Equal(expected, result.Chroma[i], 0.5);
            }
        }
    }

    [Fact]
    public void HigherSettingsSharpenMore()
    {
        if (!GpuPictures.TryCreateDevice(out var device))
            return;
        using (device)
        {
            using var enhancer = PictureEnhancer.TryCreate(device)!;
            using var uploader = new PictureUploader(device);
            var (luma, u, v) = Picture();
            var (data, planes) = GpuPictures.Build(luma, u, v, Width, Height, VideoPixelFormat.Nv12);

            var steps = new[] { Sharpness.Low, Sharpness.Medium, Sharpness.High }.Select(sharpness =>
            {
                var uploaded = uploader.Upload(data, planes, Width, Height, VideoPixelFormat.Nv12);
                var sharpened = enhancer.Apply(uploaded, 0, Width, Height, VideoPixelFormat.Nv12, Sharpened(sharpness));
                return SteepestStep(GpuPictures.Read(device, sharpened, Width, Height).Luma);
            }).ToArray();

            output.WriteLine($"Steepest step: low {steps[0]:0.0}, medium {steps[1]:0.0}, high {steps[2]:0.0}");
            Assert.True(steps[0] < steps[1] && steps[1] < steps[2]);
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
            using var enhancer = PictureEnhancer.TryCreate(device)!;
            using var uploader = new PictureUploader(device);
            var (luma, u, v) = Picture();
            var (data, planes) = GpuPictures.Build(luma, u, v, Width, Height, VideoPixelFormat.Nv12);
            var uploaded = uploader.Upload(data, planes, Width, Height, VideoPixelFormat.Nv12);
            var expected = GpuPictures.Read(device, enhancer.Apply(uploaded, 0, Width, Height, VideoPixelFormat.Nv12, Sharpened(Sharpness.Medium)), Width, Height);

            // Like a hardware decoder's surfaces: an array whose height is padded past the picture.
            using var array = device.CreateTexture2D(new Texture2DDescription(
                Vortice.DXGI.Format.NV12, Width, Height + 8, 3, 1, BindFlags.Decoder));
            device.ImmediateContext.CopySubresourceRegion(array, 2, 0, 0, 0, uploaded, 0);

            var actual = GpuPictures.Read(device, enhancer.Apply(array, 2, Width, Height, VideoPixelFormat.Nv12, Sharpened(Sharpness.Medium)), Width, Height);
            Assert.Equal(expected.Luma, actual.Luma);
            Assert.Equal(expected.Chroma, actual.Chroma);
        }
    }

    /// <summary>
    /// Dark on the left, bright on the right, with an S-shaped transition between like a blurred
    /// edge; chroma varies across.
    /// </summary>
    private static (double[] Luma, double[] U, double[] V) Picture()
    {
        var luma = new double[Width * Height];
        for (var y = 0; y < Height; y++)
        {
            for (var x = 0; x < Width; x++)
            {
                var t = Math.Clamp((x - EdgeStart) / (double)EdgeWidth, 0, 1);
                luma[(y * Width) + x] = Dark + ((Bright - Dark) * t * t * (3 - (2 * t)));
            }
        }

        var u = new double[Width * Height / 4];
        var v = new double[u.Length];
        for (var i = 0; i < u.Length; i++)
        {
            u[i] = 64 + (i % (Width / 2) / 4.0);
            v[i] = 128 + (i / (Width / 2) / 4.0);
        }

        return (luma, u, v);
    }

    private static ((double[] Luma, double[] Chroma) Input, (double[] Luma, double[] Chroma) Result) Enhance(
        ID3D11Device device, PictureEnhancer enhancer, PictureUploader uploader, (double[] Luma, double[] U, double[] V) picture, VideoPixelFormat format, Sharpness sharpness) =>
        Enhance(device, enhancer, uploader, picture, format, Sharpened(sharpness));

    private static ((double[] Luma, double[] Chroma) Input, (double[] Luma, double[] Chroma) Result) Enhance(
        ID3D11Device device, PictureEnhancer enhancer, PictureUploader uploader, (double[] Luma, double[] U, double[] V) picture, VideoPixelFormat format, Enhancement enhancement)
    {
        var (data, planes) = GpuPictures.Build(picture.Luma, picture.U, picture.V, Width, Height, format);
        var uploaded = uploader.Upload(data, planes, Width, Height, format);
        var input = GpuPictures.Read(device, uploaded, Width, Height);
        var enhanced = enhancer.Apply(uploaded, 0, Width, Height, uploader.Format, enhancement);
        return (input, GpuPictures.Read(device, enhanced, Width, Height));
    }

    private static Enhancement Sharpened(Sharpness sharpness) => new(Enhancement.SharpeningOf(sharpness), 1);

    private static double Amplitude(double[] luma)
    {
        var row = luma.AsSpan((Height / 2) * Width, Width)[16..^16];
        return (row.ToArray().Max() - row.ToArray().Min()) / 2;
    }

    private static double SteepestStep(double[] luma)
    {
        var row = (Height / 2) * Width;
        var steepest = 0.0;
        for (var x = 1; x < Width; x++)
            steepest = Math.Max(steepest, Math.Abs(luma[row + x] - luma[row + x - 1]));
        return steepest;
    }

    private static (double Lowest, double Highest) NeighbourhoodRange(double[] luma, int x, int y)
    {
        var (lowest, highest) = (double.MaxValue, double.MinValue);
        for (var dy = -1; dy <= 1; dy++)
        {
            for (var dx = -1; dx <= 1; dx++)
            {
                var value = luma[(Math.Clamp(y + dy, 0, Height - 1) * Width) + Math.Clamp(x + dx, 0, Width - 1)];
                lowest = Math.Min(lowest, value);
                highest = Math.Max(highest, value);
            }
        }

        return (lowest, highest);
    }
}
