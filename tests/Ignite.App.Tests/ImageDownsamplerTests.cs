using Hexa.NET.SDL3;
using Ignite.App.Platform;

namespace Ignite.App.Tests;

public sealed unsafe class ImageDownsamplerTests
{
    [Fact]
    public void FineCheckerboardBecomesItsAverageInsteadOfAliasing()
    {
        var source = SDL.CreateSurface(8, 8, SDLPixelFormat.Rgba32);
        Assert.False(source.IsNull);
        try
        {
            for (var y = 0; y < source.H; y++)
                for (var x = 0; x < source.W; x++)
                    SetPixel(source, x, y, (x + y) % 2 == 0 ? (byte)0 : (byte)255, 255);

            var level = ImageDownsampler.HalfSize(source);
            try
            {
                Assert.False(level.IsNull);
                Assert.Equal((4, 4), (level.W, level.H));
                for (var y = 0; y < level.H; y++)
                    for (var x = 0; x < level.W; x++)
                        Assert.Equal((128, 128, 128, 255), Pixel(level, x, y));
            }
            finally
            {
                SDL.DestroySurface(level);
            }
        }
        finally
        {
            SDL.DestroySurface(source);
        }
    }

    [Fact]
    public void TransparentPixelColorsDoNotDarkenTheVisibleEdge()
    {
        var source = SDL.CreateSurface(2, 2, SDLPixelFormat.Rgba32);
        Assert.False(source.IsNull);
        try
        {
            SetPixel(source, 0, 0, 240, 255);
            var visible = (byte*)source.Pixels;
            visible[1] = 160;
            visible[2] = 80;
            SetPixel(source, 1, 0, 0, 0);
            SetPixel(source, 0, 1, 0, 0);
            SetPixel(source, 1, 1, 0, 0);
            var level = ImageDownsampler.HalfSize(source);
            try
            {
                Assert.False(level.IsNull);
                Assert.Equal((240, 160, 80, 64), Pixel(level, 0, 0));
            }
            finally
            {
                SDL.DestroySurface(level);
            }
        }
        finally
        {
            SDL.DestroySurface(source);
        }
    }

    [Fact]
    public void FullyTransparentPixelsHaveNoResidualColor()
    {
        var source = SDL.CreateSurface(2, 2, SDLPixelFormat.Rgba32);
        Assert.False(source.IsNull);
        try
        {
            for (var y = 0; y < 2; y++)
                for (var x = 0; x < 2; x++)
                    SetPixel(source, x, y, 200, 0);
            var level = ImageDownsampler.HalfSize(source);
            try
            {
                Assert.False(level.IsNull);
                Assert.Equal((0, 0, 0, 0), Pixel(level, 0, 0));
            }
            finally
            {
                SDL.DestroySurface(level);
            }
        }
        finally
        {
            SDL.DestroySurface(source);
        }
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(1, 3)]
    [InlineData(3, 1)]
    [InlineData(3, 5)]
    public void OddDimensionsAndSinglePixelEdgesKeepTheirColor(int width, int height)
    {
        var source = SDL.CreateSurface(width, height, SDLPixelFormat.Rgba32);
        Assert.False(source.IsNull);
        try
        {
            for (var y = 0; y < height; y++)
                for (var x = 0; x < width; x++)
                    SetPixel(source, x, y, 180, 128);
            var level = ImageDownsampler.HalfSize(source);
            try
            {
                Assert.False(level.IsNull);
                Assert.Equal(((width + 1) / 2, (height + 1) / 2), (level.W, level.H));
                for (var y = 0; y < level.H; y++)
                    for (var x = 0; x < level.W; x++)
                        Assert.Equal((180, 180, 180, 128), Pixel(level, x, y));
            }
            finally
            {
                SDL.DestroySurface(level);
            }
        }
        finally
        {
            SDL.DestroySurface(source);
        }
    }

    private static void SetPixel(SDLSurfacePtr surface, int x, int y, byte color, byte alpha)
    {
        var pixel = (byte*)surface.Pixels + y * surface.Pitch + x * 4;
        pixel[0] = color;
        pixel[1] = color;
        pixel[2] = color;
        pixel[3] = alpha;
    }

    private static (int Red, int Green, int Blue, int Alpha) Pixel(SDLSurfacePtr surface, int x, int y)
    {
        var pixel = (byte*)surface.Pixels + y * surface.Pitch + x * 4;
        return (pixel[0], pixel[1], pixel[2], pixel[3]);
    }
}
