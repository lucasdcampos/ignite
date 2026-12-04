using System.Numerics;
using Hexa.NET.ImGui;

namespace Ignite.App.Ui;

/// <summary>Soft gradients for launcher surfaces and the welcome's blue horizon.</summary>
internal static unsafe class LauncherGraphics
{
    public static void RoundedGradient(ImDrawListPtr draw, Vector2 min, Vector2 max, Vector4 start, Vector4 end, float rounding, bool horizontal = false)
    {
        var first = draw.VtxBuffer.Size;
        draw.AddRectFilled(min, max, uint.MaxValue, rounding);
        for (var i = first; i < draw.VtxBuffer.Size; i++)
        {
            ref var vertex = ref draw.VtxBuffer.Data[i];
            var position = horizontal ? (vertex.Pos.X - min.X) / (max.X - min.X) : (vertex.Pos.Y - min.Y) / (max.Y - min.Y);
            var color = Vector4.Lerp(start, end, Math.Clamp(position, 0, 1));
            color.W *= (vertex.Col >> 24) / 255f;
            vertex.Col = Theme.U32(color);
        }
    }

    public static void Horizon(ImDrawListPtr draw, Vector2 origin, Vector2 size)
    {
        const int segments = 48;
        const int bands = 24;
        var p0 = origin + size * new Vector2(-0.12f, 1.1f);
        var p1 = origin + size * new Vector2(0.35f, 0.58f);
        var p2 = origin + size * new Vector2(0.8f, 0.64f);
        var p3 = origin + size * new Vector2(1.12f, 0.17f);
        var blue = new Vector4(0.1f, 0.36f, 0.95f, 1);
        var flags = draw.Flags;
        // These quads share edges; antialiasing each one would leave seams in the ribbon.
        draw.Flags &= ~ImDrawListFlags.AntiAliasedFill;

        Vector2 Point(float t)
        {
            var u = 1 - t;
            return u * u * u * p0 + 3 * u * u * t * p1 + 3 * u * t * t * p2 + t * t * t * p3;
        }

        uint Color(Vector2 point, float intensity)
        {
            // Fade into the parent background before reaching the banner's clipping edges.
            var edge = Math.Clamp(MathF.Min(point.X - origin.X, origin.X + size.X - point.X) / Theme.Dp(60), 0, 1);
            var bottom = Math.Clamp((origin.Y + size.Y - point.Y) / Theme.Dp(56), 0, 1);
            return Theme.U32(Theme.WithAlpha(blue, intensity * edge * bottom * bottom));
        }

        static float Intensity(float offset) =>
            0.13f * MathF.Exp(-offset * offset / (2 * 32 * 32)) + 0.16f * MathF.Exp(-offset * offset / (2 * 6 * 6));

        for (var band = 0; band < bands; band++)
        {
            var offset0 = -80 + band * 10;
            var offset1 = offset0 + 10;
            var intensity0 = Intensity(offset0);
            var intensity1 = Intensity(offset1);
            for (var segment = 0; segment < segments; segment++)
            {
                var a = Point(segment / (float)segments);
                var b = Point((segment + 1) / (float)segments);
                var topLeft = a + Theme.Dp(0, offset0);
                var topRight = b + Theme.Dp(0, offset0);
                var bottomRight = b + Theme.Dp(0, offset1);
                var bottomLeft = a + Theme.Dp(0, offset1);
                var first = draw.VtxBuffer.Size;
                draw.AddQuadFilled(topLeft, topRight, bottomRight, bottomLeft, uint.MaxValue);
                draw.VtxBuffer.Data[first].Col = Color(topLeft, intensity0);
                draw.VtxBuffer.Data[first + 1].Col = Color(topRight, intensity0);
                draw.VtxBuffer.Data[first + 2].Col = Color(bottomRight, intensity1);
                draw.VtxBuffer.Data[first + 3].Col = Color(bottomLeft, intensity1);
            }
        }
        draw.Flags = flags;
    }
}
