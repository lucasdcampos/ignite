using Hexa.NET.SDL3;
using Ignite.App.Platform;

namespace Ignite.App.Tests;

public sealed unsafe class WindowIconTests
{
    [Fact]
    public void ConsoleArtworkLoadsWithTransparency()
    {
        var art = EmbeddedPng.Load("Images.ps5.png");
        Assert.False(art.IsNull);
        try
        {
            Assert.True(art.H > art.W);
            float red, green, blue, alpha;
            Assert.True(SDL.ReadSurfacePixelFloat(art, 0, 0, &red, &green, &blue, &alpha));
            Assert.Equal(0, alpha);
            Assert.True(SDL.ReadSurfacePixelFloat(art, art.W / 2, art.H / 2, &red, &green, &blue, &alpha));
            Assert.True(alpha > 0.9f);
        }
        finally
        {
            SDL.DestroySurface(art);
        }
    }

    [Fact]
    public void EmbeddedIconLoadsWithEveryAlternateSize()
    {
        var icon = WindowIcon.Load();
        Assert.False(icon.IsNull);
        try
        {
            int count;
            var images = SDL.GetSurfaceImages(icon, &count);
            var sizes = new List<(int W, int H)>();
            for (var i = 0; i < count; i++)
                sizes.Add((images[i]->W, images[i]->H));
            SDL.Free(images);

            Assert.Equal([WindowIcon.BaseSize, .. WindowIcon.AlternateSizes], sizes.Select(s => s.W));
            Assert.All(sizes, s => Assert.Equal(s.W, s.H));
        }
        finally
        {
            SDL.DestroySurface(icon);
        }
    }
}
