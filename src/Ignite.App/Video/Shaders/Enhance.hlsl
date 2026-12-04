// Sharpening and saturation of the decoded picture (docs/architecture.md#picture-enhancement).
//
// Luma gets an unsharp mask: the pixel moves away from a 5x5 blur of itself by Sharpening
// times the difference. The result may leave the range of its 3x3 neighbourhood only by a
// little: enough to bring back fine texture, which a strict clamp would leave untouched since
// its peaks are the neighbourhood's extremes, but not enough to draw visible halos along strong
// edges. Chroma, at quarter resolution, is not sharpened: the eye sees detail mostly in luma.
// Saturation scales chroma's distance from neutral grey.

cbuffer Constants : register(b0)
{
    uint2 Size;
    float Sharpening;
    float Saturation;
    // Neutral chroma and the limited range's ends, which differ between 8 and 10 bits.
    float ChromaNeutral;
    float ChromaLowest;
    float ChromaHighest;
};

// Allowed overshoot past the 3x3 range, as a share of that range...
static const float Overshoot = 0.25;
// ...and at most about 5 of 255 levels.
static const float MaxOvershoot = 0.02;
static const float Binomial[5] = { 1, 4, 6, 4, 1 };

Texture2D<float> Luma : register(t0);
Texture2D<float2> Chroma : register(t1);
RWTexture2D<unorm float> OutLuma : register(u0);
RWTexture2D<unorm float2> OutChroma : register(u1);

float LumaAt(int2 position)
{
    return Luma[clamp(position, int2(0, 0), int2(Size) - 1)];
}

float Sharpen(int2 position)
{
    float center = Luma[position];
    float lowest = center;
    float highest = center;
    float blurred = 0;
    [unroll]
    for (int y = -2; y <= 2; y++)
    {
        [unroll]
        for (int x = -2; x <= 2; x++)
        {
            float neighbour = LumaAt(position + int2(x, y));
            blurred += Binomial[x + 2] * Binomial[y + 2] * neighbour;
            if (abs(x) <= 1 && abs(y) <= 1)
            {
                lowest = min(lowest, neighbour);
                highest = max(highest, neighbour);
            }
        }
    }

    blurred /= 256;
    float slack = min(Overshoot * (highest - lowest), MaxOvershoot);
    return clamp(center + Sharpening * (center - blurred), lowest - slack, highest + slack);
}

[numthreads(8, 8, 1)]
void Enhance(uint3 id : SV_DispatchThreadID)
{
    if (any(id.xy >= Size))
        return;

    int2 position = int2(id.xy);
    OutLuma[position] = Sharpening > 0 ? Sharpen(position) : Luma[position];

    if (all((id.xy & 1) == 0))
    {
        float2 chroma = Chroma[id.xy / 2];
        OutChroma[id.xy / 2] = clamp(ChromaNeutral + Saturation * (chroma - ChromaNeutral), ChromaLowest, ChromaHighest);
    }
}
