// Motion-compensated frame interpolation (docs/architecture.md#smooth-motion).
//
// Vectors are in full-resolution pixels and point from the previous picture to the next one.
// Matching is bilateral: a vector is judged by sampling the previous picture half a vector
// back and the next picture half a vector forward from the same midpoint position. The
// field is reused at each requested time, with its midpoint coordinates adjusted before
// sampling. Every output pixel has a source in both pictures and nothing is left as a hole.

cbuffer Constants : register(b0)
{
    uint2 DestSize;
    uint2 SourceSize;
    uint2 ParentSize;
    float LevelScale;
    int SearchRadius;
    float Position;
};

// Level pixels covered by one motion vector. Must match MotionInterpolator.CellSize.
static const float CellSize = 4;
// Cost added per level pixel a vector strays from its prediction, so flat areas, where any
// vector matches, keep the motion of their surroundings.
static const float Smoothness = 0.002;
// Static parts of the picture (HUD, subtitles) must not wobble, so standing still wins ties.
static const float ZeroBias = 0.9;
// When building the picture, the smooth vector field is preferred over its neighbours.
static const float FieldBias = 0.8;
// Mean luma difference (about 3 of 255 levels, above compression noise) below which a block
// counts as unchanged between the two pictures.
static const float StaticThreshold = 0.012;

Texture2D<float> Prev : register(t0);
Texture2D<float> Next : register(t1);
Texture2D<float2> Field : register(t2);
Texture2D<float2> PrevChroma : register(t3);
Texture2D<float2> NextChroma : register(t4);
RWTexture2D<float> OutLevel : register(u0);
RWTexture2D<float2> OutField : register(u1);
RWTexture2D<unorm float> OutLuma : register(u2);
RWTexture2D<unorm float2> OutChroma : register(u3);
SamplerState Linear : register(s0);

// Prev to the next pyramid level (half the size of SourceSize).
[numthreads(8, 8, 1)]
void Downsample(uint3 id : SV_DispatchThreadID)
{
    if (any(id.xy >= DestSize))
        return;
    int2 last = int2(SourceSize) - 1;
    int2 p = int2(id.xy) * 2;
    float sum = Prev.Load(int3(min(p, last), 0))
        + Prev.Load(int3(min(p + int2(1, 0), last), 0))
        + Prev.Load(int3(min(p + int2(0, 1), last), 0))
        + Prev.Load(int3(min(p + int2(1, 1), last), 0));
    OutLevel[id.xy] = sum * 0.25;
}

float2 CellCentre(uint2 cell)
{
    return float2(cell) * CellSize + CellSize / 2;
}

// Mean absolute difference over an 8x8 window around a cell centre, each picture moved half
// the vector (in level pixels) in opposite directions.
float MatchCost(float2 centre, float2 halfVector)
{
    float2 texel = 1.0 / float2(SourceSize);
    float sum = 0;
    [loop]
    for (int y = -4; y < 4; y++)
    {
        [unroll]
        for (int x = -4; x < 4; x++)
        {
            float2 p = centre + float2(x + 0.5, y + 0.5);
            sum += abs(Prev.SampleLevel(Linear, (p - halfVector) * texel, 0) - Next.SampleLevel(Linear, (p + halfVector) * texel, 0));
        }
    }
    return sum / 64;
}

float VectorCost(float2 centre, float2 v, float2 predicted)
{
    float cost = MatchCost(centre, v * (0.5 / LevelScale)) + Smoothness * dot(abs(v - predicted), 1) / LevelScale;
    return all(v == 0) ? cost * ZeroBias : cost;
}

// Exhaustive search on the coarsest level, SearchRadius level pixels around zero.
[numthreads(8, 8, 1)]
void Search(uint3 id : SV_DispatchThreadID)
{
    if (any(id.xy >= DestSize))
        return;
    float2 centre = CellCentre(id.xy);
    float2 best = 0;
    float bestCost = VectorCost(centre, 0, 0);
    for (int y = -SearchRadius; y <= SearchRadius; y++)
    {
        for (int x = -SearchRadius; x <= SearchRadius; x++)
        {
            float2 v = float2(x, y) * LevelScale;
            float cost = VectorCost(centre, v, 0);
            if (cost < bestCost)
            {
                bestCost = cost;
                best = v;
            }
        }
    }
    OutField[id.xy] = best;
}

// One level finer: the parent cell's vector and its neighbours' are the candidates, and the
// best one is refined by one level pixel and then by half of one.
[numthreads(8, 8, 1)]
void Refine(uint3 id : SV_DispatchThreadID)
{
    if (any(id.xy >= DestSize))
        return;
    float2 centre = CellCentre(id.xy);
    int2 parent = int2(id.xy / 2);
    int2 last = int2(ParentSize) - 1;
    float2 predicted = Field.Load(int3(min(parent, last), 0));
    float2 best = 0;
    float bestCost = VectorCost(centre, 0, predicted);
    [loop]
    for (int y = -1; y <= 1; y++)
    {
        [loop]
        for (int x = -1; x <= 1; x++)
        {
            float2 v = Field.Load(int3(clamp(parent + int2(x, y), 0, last), 0));
            float cost = VectorCost(centre, v, predicted);
            if (cost < bestCost)
            {
                bestCost = cost;
                best = v;
            }
        }
    }

    [loop]
    for (int refinement = 0; refinement < 2; refinement++)
    {
        float stride = LevelScale * (refinement == 0 ? 1.0 : 0.5);
        float2 around = best;
        [loop]
        for (int y = -1; y <= 1; y++)
        {
            [loop]
            for (int x = -1; x <= 1; x++)
            {
                if (x == 0 && y == 0)
                    continue;
                float2 v = around + float2(x, y) * stride;
                float cost = VectorCost(centre, v, predicted);
                if (cost < bestCost)
                {
                    bestCost = cost;
                    best = v;
                }
            }
        }
    }
    OutField[id.xy] = best;
}

void Order(inout float a, inout float b)
{
    float low = min(a, b);
    b = max(a, b);
    a = low;
}

// Median of nine values with a fixed exchange network.
float Median9(float p[9])
{
    Order(p[1], p[2]); Order(p[4], p[5]); Order(p[7], p[8]);
    Order(p[0], p[1]); Order(p[3], p[4]); Order(p[6], p[7]);
    Order(p[1], p[2]); Order(p[4], p[5]); Order(p[7], p[8]);
    Order(p[0], p[3]); Order(p[5], p[8]); Order(p[4], p[7]);
    Order(p[3], p[6]); Order(p[1], p[4]); Order(p[2], p[5]);
    Order(p[4], p[7]); Order(p[4], p[2]); Order(p[6], p[4]);
    Order(p[4], p[2]);
    return p[4];
}

// Component-wise 3x3 median of the field: removes single wrong vectors without blurring the
// edges between objects that move differently.
[numthreads(8, 8, 1)]
void Median(uint3 id : SV_DispatchThreadID)
{
    if (any(id.xy >= DestSize))
        return;
    int2 last = int2(DestSize) - 1;
    float xs[9];
    float ys[9];
    [unroll]
    for (int i = 0; i < 9; i++)
    {
        float2 v = Field.Load(int3(clamp(int2(id.xy) + int2(i % 3 - 1, i / 3 - 1), 0, last), 0));
        xs[i] = v.x;
        ys[i] = v.y;
    }
    OutField[id.xy] = float2(Median9(xs), Median9(ys));
}

// The field interpolated between cell centres, at a full-resolution position.
float2 FieldAt(float2 position)
{
    float2 f = position / (CellSize * LevelScale) - 0.5;
    int2 c = int2(floor(f));
    float2 t = f - c;
    int2 last = int2(ParentSize) - 1;
    float2 a = Field.Load(int3(clamp(c, 0, last), 0));
    float2 b = Field.Load(int3(clamp(c + int2(1, 0), 0, last), 0));
    float2 d = Field.Load(int3(clamp(c + int2(0, 1), 0, last), 0));
    float2 e = Field.Load(int3(clamp(c + int2(1, 1), 0, last), 0));
    return lerp(lerp(a, b, t.x), lerp(d, e, t.x), t.y);
}

// The field lives at the midpoint; find that coordinate from the requested picture's position.
float2 FieldAtTime(float2 position)
{
    float2 v = FieldAt(position);
    return FieldAt(position + (0.5 - Position) * v);
}

// Difference after warping both sources to the requested time, around a 2x2 block.
float BlockError(float2 topLeft, float2 motion, float2 texel)
{
    float sum = 0;
    [unroll]
    for (int y = -1; y < 3; y++)
    {
        [unroll]
        for (int x = -1; x < 3; x++)
        {
            float2 p = topLeft + float2(x + 0.5, y + 0.5);
            sum += abs(Prev.SampleLevel(Linear, (p - Position * motion) * texel, 0) - Next.SampleLevel(Linear, (p + (1 - Position) * motion) * texel, 0));
        }
    }
    return sum;
}

// Builds the requested picture, one thread per chroma sample (2x2 luma pixels). A block that
// did not change between the pictures stands still: bilateral matching alone can look through
// a static overlay to the moving background behind it, and the overlay would vanish. Other
// blocks pick the vector that matches best among the smooth field, the field one cell away in
// each direction (an object's edge may belong to its neighbour's motion) and standing still.
[numthreads(8, 8, 1)]
void Compose(uint3 id : SV_DispatchThreadID)
{
    if (any(id.xy >= DestSize))
        return;
    float2 texel = 1.0 / float2(SourceSize);
    float2 topLeft = float2(id.xy) * 2;
    float2 centre = topLeft + 1;
    float cell = CellSize * LevelScale;

    float2 best = 0;
    float bestError = BlockError(topLeft, 0, texel);
    if (bestError >= StaticThreshold * 16)
    {
        bestError *= ZeroBias;
        float2 candidates[5] =
        {
            FieldAtTime(centre),
            FieldAtTime(centre + float2(-cell, 0)),
            FieldAtTime(centre + float2(cell, 0)),
            FieldAtTime(centre + float2(0, -cell)),
            FieldAtTime(centre + float2(0, cell)),
        };
        [loop]
        for (int i = 0; i < 5; i++)
        {
            float error = BlockError(topLeft, candidates[i], texel) * (i == 0 ? FieldBias : 1);
            if (error < bestError)
            {
                bestError = error;
                best = candidates[i];
            }
        }
    }

    float2 prevVector = best * Position;
    float2 nextVector = best * (1 - Position);
    [unroll]
    for (int y = 0; y < 2; y++)
    {
        [unroll]
        for (int x = 0; x < 2; x++)
        {
            float2 p = topLeft + float2(x + 0.5, y + 0.5);
            OutLuma[id.xy * 2 + uint2(x, y)] = lerp(Prev.SampleLevel(Linear, (p - prevVector) * texel, 0), Next.SampleLevel(Linear, (p + nextVector) * texel, 0), Position);
        }
    }

    float2 uv = (float2(id.xy) + 0.5) / float2(DestSize);
    OutChroma[id.xy] = lerp(PrevChroma.SampleLevel(Linear, uv - prevVector * texel, 0), NextChroma.SampleLevel(Linear, uv + nextVector * texel, 0), Position);
}
