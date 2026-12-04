using System.Numerics;
using Hexa.NET.ImGui;
using Hexa.NET.SDL3;
using Ignite.App.Platform;

namespace Ignite.App.Ui;

/// <summary>The transparent PS5 product illustration used by the welcome and console cards.</summary>
internal static class ConsoleArt
{
    private static Texture[] _textures = [];
    private static float _aspect;

    /// <summary>Uploads prefiltered image levels once; SDL frees the textures with the renderer.</summary>
    public static unsafe void Load(SDLRendererPtr renderer)
    {
        var surface = EmbeddedPng.Load("Images.ps5.png");
        if (surface.IsNull)
            return;
        _aspect = surface.W / (float)surface.H;
        var textures = new List<Texture>();
        try
        {
            while (!surface.IsNull)
            {
                var texture = SDL.CreateTextureFromSurface(renderer, surface);
                if (!texture.IsNull)
                {
                    SDL.SetTextureScaleMode(texture, SDLScaleMode.Linear);
                    textures.Add(new Texture((nint)texture.Handle, surface.H));
                }
                if (surface.H <= 64)
                    break;
                var smaller = ImageDownsampler.HalfSize(surface);
                SDL.DestroySurface(surface);
                surface = smaller;
            }
        }
        finally
        {
            if (!surface.IsNull)
                SDL.DestroySurface(surface);
        }
        _textures = [.. textures];
    }

    public static unsafe void Draw(ImDrawListPtr draw, Vector2 origin, float height, float opacity = 1, bool blue = false, float fadeStart = 1, float fadeEnd = 1)
    {
        if (_textures.Length == 0)
            return;
        var pixelHeight = height * ImGui.GetIO().DisplayFramebufferScale.Y;
        var texture = _textures[0];
        foreach (var level in _textures)
        {
            if (level.Height < pixelHeight)
                break;
            texture = level;
        }
        var tint = blue ? new Vector4(0.48f, 0.64f, 0.94f, opacity) : new Vector4(1, 1, 1, opacity);
        DrawImage(draw, new ImTextureRef(null, new ImTextureID(texture.Handle)), origin,
            new Vector2(height * _aspect, height), tint, fadeStart, fadeEnd);
    }

    /// <summary>Fades the image's own alpha, leaving the background visible without an overlay rectangle.</summary>
    internal static unsafe void DrawImage(ImDrawListPtr draw, ImTextureRef texture, Vector2 origin, Vector2 size, Vector4 tint, float fadeStart = 1, float fadeEnd = 1)
    {
        draw.AddImage(texture, origin, origin + size * new Vector2(1, fadeStart), Vector2.Zero, new Vector2(1, fadeStart), Theme.U32(tint));
        if (fadeStart >= fadeEnd)
            return;
        const int strips = 24;
        for (var i = 0; i < strips; i++)
        {
            var t0 = i / (float)strips;
            var t1 = (i + 1) / (float)strips;
            var top = fadeStart + (fadeEnd - fadeStart) * t0;
            var bottom = fadeStart + (fadeEnd - fadeStart) * t1;
            var alpha0 = 1 - t0 * t0 * (3 - 2 * t0);
            var alpha1 = 1 - t1 * t1 * (3 - 2 * t1);
            var first = draw.VtxBuffer.Size;
            draw.AddImage(texture, origin + size * new Vector2(0, top), origin + size * new Vector2(1, bottom),
                new Vector2(0, top), new Vector2(1, bottom), Theme.U32(tint));
            draw.VtxBuffer.Data[first].Col = Theme.U32(tint with { W = tint.W * alpha0 });
            draw.VtxBuffer.Data[first + 1].Col = Theme.U32(tint with { W = tint.W * alpha0 });
            draw.VtxBuffer.Data[first + 2].Col = Theme.U32(tint with { W = tint.W * alpha1 });
            draw.VtxBuffer.Data[first + 3].Col = Theme.U32(tint with { W = tint.W * alpha1 });
        }
    }

    private readonly record struct Texture(nint Handle, int Height);
}
