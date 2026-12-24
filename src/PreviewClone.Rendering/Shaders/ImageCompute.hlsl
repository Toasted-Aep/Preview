// Preview Clone - offscreen image compute shaders for GpuImageAdjustmentProcessor (DXC, Shader Model 6.0).
//
// Root signature (built in C# by ImageComputePipeline):
//   b0          root CBV (BakeConstants or HistogramConstants)
//   t0          source tile SRV (descriptor table)
//   t1          gain-map SRV (descriptor table; null SRV when unused)
//   u0          output UAV (descriptor table): float4 per pixel (CSAdjust) or 1028 uint counters (CSHistogram)
//
// The C# side compiles this file twice: once as is (CSAdjust) and once with PREVIEWCLONE_HISTOGRAM defined (CSHistogram).

#include "ColorPipeline.hlsli"

Texture2D<float4> Source : register(t0);
Texture2D<float4> GainMap : register(t1);

#ifndef PREVIEWCLONE_HISTOGRAM

cbuffer BakeConstants : register(b0)
{
    ColorParams Color;
    int4 Region;    // xy = origin of the output block inside the source texture, zw = output block size
    int4 Bounds;    // xy = size of the uploaded (valid) part of the source texture, zw = image position of texel (0, 0)
    float4 Image;   // xy = full image size (the gain map's base size)
    uint4 Mode;     // x = decode mode, y = output row stride in elements
};

RWStructuredBuffer<float4> Output : register(u0);

// Decodes a texel of the uploaded block (clamped to it; at image edges the block edge is the image edge) and applies the
// gain map at its absolute image position, like CpuImageAdjustmentProcessor.DecodeRow.
float4 DecodeAt(int2 local)
{
    local = clamp(local, int2(0, 0), Bounds.xy - 1);
    float4 c = DecodeSource(Source.Load(int3(local, 0)), Mode.x);
    if ((Color.Flags.x & StageGainMap) != 0)
    {
        float2 basePixel = float2(local + Bounds.zw) + 0.5;
        c.rgb = ApplyGainMap(c.rgb, SampleGainMap(GainMap, basePixel, Image.xy, Color.Flags), Color);
    }

    return c;
}

[numthreads(8, 8, 1)]
void CSAdjust(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= (uint)Region.z || id.y >= (uint)Region.w)
    {
        return;
    }

    int2 p = Region.xy + int2(id.xy);
    float4 c = DecodeAt(p);
    if ((Color.Flags.x & StageSharpen) != 0)
    {
        float3 blur = 4.0 * c.rgb;
        blur += 2.0 * (DecodeAt(p + int2(-1, 0)).rgb + DecodeAt(p + int2(1, 0)).rgb
                       + DecodeAt(p + int2(0, -1)).rgb + DecodeAt(p + int2(0, 1)).rgb);
        blur += DecodeAt(p + int2(-1, -1)).rgb + DecodeAt(p + int2(1, -1)).rgb
                + DecodeAt(p + int2(-1, 1)).rgb + DecodeAt(p + int2(1, 1)).rgb;
        c.rgb = ApplySharpen(c.rgb, blur / 16.0, Color);
    }

    c.rgb = ApplyPointOperations(c.rgb, Color);
    Output[id.y * Mode.y + id.x] = c;
}

#else

static const uint BinCount = 256;
static const uint CounterCount = 4 * BinCount + 4;

// Histogram source kinds (HistogramSourceKind in C#).
static const uint HistBgraStraight = 0;
static const uint HistBgraPremultiplied = 1;
static const uint HistGray = 2;
static const uint HistFloatPremultiplied = 3;

cbuffer HistogramConstants : register(b0)
{
    int4 HRegion;            // xy = origin inside the source texture, zw = block size
    uint4 HMode;             // x = source kind
    float4 Lut[64];          // the 256-entry sRGB byte -> linear table of ColorSpaces.SrgbByteToLinear
    float4 Thresholds[64];   // [i] = smallest linear value whose bin is i (rounded up to float); [0] = -FLT_MAX
};

RWStructuredBuffer<uint> Counters : register(u0);

groupshared uint LocalCounters[CounterCount];

float LutValue(uint i)
{
    return Lut[i >> 2][i & 3];
}

float Threshold(uint i)
{
    return Thresholds[i >> 2][i & 3];
}

// round(clamp(LinearToSrgb(v), 0, 1) * 255) with NaN -> 0, evaluated exactly through the precomputed thresholds.
uint BinOf(float v)
{
    uint lo = 0;
    uint hi = BinCount - 1;
    [unroll]
    for (int i = 0; i < 8; i++)
    {
        uint mid = (lo + hi + 1) >> 1;
        if (Threshold(mid) <= v)
        {
            lo = mid;
        }
        else
        {
            hi = mid - 1;
        }
    }

    return lo;
}

void Count(uint r, uint g, uint b, uint l)
{
    InterlockedAdd(LocalCounters[r], 1);
    InterlockedAdd(LocalCounters[BinCount + g], 1);
    InterlockedAdd(LocalCounters[2 * BinCount + b], 1);
    InterlockedAdd(LocalCounters[3 * BinCount + l], 1);
}

[numthreads(16, 16, 1)]
void CSHistogram(uint3 id : SV_DispatchThreadID, uint groupIndex : SV_GroupIndex)
{
    for (uint i = groupIndex; i < CounterCount; i += 256)
    {
        LocalCounters[i] = 0;
    }

    GroupMemoryBarrierWithGroupSync();

    if (id.x < (uint)HRegion.z && id.y < (uint)HRegion.w)
    {
        float4 s = Source.Load(int3(HRegion.xy + int2(id.xy), 0));
        uint kind = HMode.x;
        if (kind == HistGray)
        {
            uint v = (uint)round(saturate(s.r) * 255.0);
            Count(v, v, v, v);
        }
        else if (kind == HistFloatPremultiplied)
        {
            precise float a = s.a;
            if (a > 0.0)
            {
                precise float3 c = s.rgb;
                if (a != 1.0)
                {
                    precise float k = 1.0 / a;
                    c *= k;
                }

                float lum = dot(c, Rec709Luma);
                Count(BinOf(c.r), BinOf(c.g), BinOf(c.b), BinOf(lum));
                if (c.r > 1.0) InterlockedAdd(LocalCounters[4 * BinCount], 1);
                if (c.g > 1.0) InterlockedAdd(LocalCounters[4 * BinCount + 1], 1);
                if (c.b > 1.0) InterlockedAdd(LocalCounters[4 * BinCount + 2], 1);
                if (lum > 1.0) InterlockedAdd(LocalCounters[4 * BinCount + 3], 1);
            }
        }
        else
        {
            uint4 v = (uint4)round(saturate(s) * 255.0);
            uint a = v.a;
            if (a != 0)
            {
                uint3 c = v.rgb;
                if (kind == HistBgraPremultiplied && a < 255)
                {
                    c = min(255u, (c * 255u + a / 2u) / a);
                }

                float lum = Rec709Luma.r * LutValue(c.r) + Rec709Luma.g * LutValue(c.g) + Rec709Luma.b * LutValue(c.b);
                Count(c.r, c.g, c.b, BinOf(lum));
            }
        }
    }

    GroupMemoryBarrierWithGroupSync();

    for (uint j = groupIndex; j < CounterCount; j += 256)
    {
        uint n = LocalCounters[j];
        if (n != 0)
        {
            InterlockedAdd(Counters[j], n);
        }
    }
}

#endif
