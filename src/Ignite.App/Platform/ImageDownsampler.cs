using Hexa.NET.SDL3;

namespace Ignite.App.Platform;

/// <summary>Prefilters image levels before large reductions by SDL's bilinear sampler.</summary>
internal static unsafe class ImageDownsampler
{
    /// <summary>Returns a new half-size RGBA surface; the caller owns it.</summary>
    public static SDLSurfacePtr HalfSize(SDLSurfacePtr source)
    {
        var rgba = SDL.ConvertSurface(source, SDLPixelFormat.Rgba32);
        if (rgba.IsNull)
            return default;
        try
        {
            var reduced = SDL.CreateSurface((rgba.W + 1) / 2, (rgba.H + 1) / 2, SDLPixelFormat.Rgba32);
            if (reduced.IsNull)
                return default;

            for (var y = 0; y < reduced.H; y++)
            {
                var output = (byte*)reduced.Pixels + y * reduced.Pitch;
                for (var x = 0; x < reduced.W; x++)
                {
                    var alpha = 0;
                    var red = 0;
                    var green = 0;
                    var blue = 0;
                    var count = 0;
                    for (var sy = y * 2; sy < Math.Min(y * 2 + 2, rgba.H); sy++)
                    {
                        var row = (byte*)rgba.Pixels + sy * rgba.Pitch;
                        for (var sx = x * 2; sx < Math.Min(x * 2 + 2, rgba.W); sx++)
                        {
                            var pixel = row + sx * 4;
                            alpha += pixel[3];
                            red += pixel[0] * pixel[3];
                            green += pixel[1] * pixel[3];
                            blue += pixel[2] * pixel[3];
                            count++;
                        }
                    }

                    // Average premultiplied colors, then restore straight alpha for SDL blending.
                    // Hidden colors in transparent PNG pixels must not darken the silhouette.
                    var target = output + x * 4;
                    target[0] = alpha == 0 ? (byte)0 : (byte)((red + alpha / 2) / alpha);
                    target[1] = alpha == 0 ? (byte)0 : (byte)((green + alpha / 2) / alpha);
                    target[2] = alpha == 0 ? (byte)0 : (byte)((blue + alpha / 2) / alpha);
                    target[3] = (byte)((alpha + count / 2) / count);
                }
            }

            return reduced;
        }
        finally
        {
            SDL.DestroySurface(rgba);
        }
    }
}
