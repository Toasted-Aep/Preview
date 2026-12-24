// Preview Clone - shared canvas shaders (compiled at runtime with DXC to Shader Model 6.0 DXIL).
//
// Root signature (built in C# by CanvasPipeline):
//   b0          16 root constants (DrawConstants below)
//   t0          tile / canvas SRV (descriptor table, pixel stage)
//   t1          gain-map SRV of the tile (descriptor table, pixel stage; null SRV when unused)
//   t2          photo-mask SRV of the tile (descriptor table, pixel stage; null SRV when unused)
//   b1          root CBV with the tile's ColorParams (pixel stage; a neutral block when unused)
//   s0          static linear/clamp sampler (pixel stage)
//
// The canvas is linear scRGB with premultiplied alpha in an R16G16B16A16_FLOAT render target; 1.0 is SDR white.

#include "ColorPipeline.hlsli"

cbuffer DrawConstants : register(b0)
{
    // Composite pass: xy = quad origin in NDC, zw = NDC vector along the quad's u axis.
    float4 OriginAxisU;
    // Composite pass: xy = NDC vector along the quad's v axis, z = layer opacity, w = mode (uint bits; bit 8 = colour pipeline).
    // Present pass:   w = present mode (uint bits).
    float4 AxisVOpacityMode;
    // Composite pass: xy = source UV origin, zw = source UV extent.
    // Present pass:   x = output scale (SDR white in scRGB units), y = headroom (in SDR whites), z = knee start.
    float4 UvRect;
    // Composite pass: linear, premultiplied colour for solid layers.
    float4 SolidColor;
};

cbuffer TileColor : register(b1)
{
    ColorParams Color;
};

Texture2D<float4> Source : register(t0);
Texture2D<float4> GainMap : register(t1);
Texture2D<float4> PhotoMask : register(t2);
SamplerState LinearClamp : register(s0);

static const uint ModeMask = 0xFFu;
static const uint ModeColorPipelineBit = 0x100u;

static const uint PresentScRgb = 0;              // FP16 scRGB swap chain: tone-map to the headroom, scale SDR white
static const uint PresentEncodeSrgb = 1;         // 8-bit swap chain: tone-map to 1.0 (a clamp), linear -> sRGB transfer

struct CompositeVertex
{
    float4 Position : SV_Position;
    float2 Uv : TEXCOORD0;
};

CompositeVertex VSComposite(uint vertexId : SV_VertexID)
{
    // Triangle strip: 0 = (0,0), 1 = (1,0), 2 = (0,1), 3 = (1,1).
    float2 unit = float2(vertexId & 1, vertexId >> 1);
    CompositeVertex output;
    float2 ndc = OriginAxisU.xy + (unit.x * OriginAxisU.zw) + (unit.y * AxisVOpacityMode.xy);
    output.Position = float4(ndc, 0.0, 1.0);
    output.Uv = UvRect.xy + (unit * UvRect.zw);
    return output;
}

// Decodes the tile at uv and applies the gain map at the same base position (straight linear RGB + alpha).
float4 DecodeTile(float2 uv, uint mode)
{
    float4 c = DecodeSource(Source.Sample(LinearClamp, uv), mode);
    if ((Color.Flags.x & StageGainMap) != 0)
    {
        float3 gain = SampleGainMap(GainMap, uv * Color.SourceSize.xy, Color.SourceSize.xy, Color.Flags);
        c.rgb = ApplyGainMap(c.rgb, gain, Color);
    }

    return c;
}

// The neighbour at a whole-texel offset, clamped to the tile like the CPU reference clamps rows and columns.
float3 DecodeNeighbour(float2 uv, float2 offset, uint mode)
{
    float2 lo = 0.5 * Color.SourceSize.zw;
    float2 p = clamp(uv + offset * Color.SourceSize.zw, lo, 1.0 - lo);
    return DecodeTile(p, mode).rgb;
}

// The Milestone 2 per-tile colour pipeline (see ColorPipeline.hlsli for the order).
float4 ColorPipeline(float2 uv, uint mode)
{
    float4 c = DecodeTile(uv, mode);
    uint stages = Color.Flags.x;
    if ((stages & StageSharpen) != 0)
    {
        // 3x3 binomial blur (1 2 1 / 2 4 2 / 1 2 1) / 16 of the decoded neighbours (AdjustmentMath.Sharpen).
        float3 blur = 4.0 * c.rgb;
        blur += 2.0 * (DecodeNeighbour(uv, float2(-1, 0), mode) + DecodeNeighbour(uv, float2(1, 0), mode)
                       + DecodeNeighbour(uv, float2(0, -1), mode) + DecodeNeighbour(uv, float2(0, 1), mode));
        blur += DecodeNeighbour(uv, float2(-1, -1), mode) + DecodeNeighbour(uv, float2(1, -1), mode)
                + DecodeNeighbour(uv, float2(-1, 1), mode) + DecodeNeighbour(uv, float2(1, 1), mode);
        c.rgb = ApplySharpen(c.rgb, blur / 16.0, Color);
    }

    c.rgb = ApplyPointOperations(c.rgb, Color);
    if ((stages & StageDarkAppearance) != 0)
    {
        float3 mapped = DarkAppearanceMap(c.rgb, Color);
        float m = (stages & StagePhotoMask) != 0 ? saturate(PhotoMask.Sample(LinearClamp, uv).r) : 0.0;
        c.rgb = mapped * (1.0 - m) + c.rgb * m;
    }

    return float4(c.rgb * c.a, c.a);
}

float4 PSComposite(CompositeVertex input) : SV_Target
{
    uint bits = asuint(AxisVOpacityMode.w);
    uint mode = bits & ModeMask;
    float opacity = AxisVOpacityMode.z;
    float4 color;

    if (mode == ModeSolid)
    {
        color = SolidColor;
    }
    else if ((bits & ModeColorPipelineBit) != 0)
    {
        color = ColorPipeline(input.Uv, mode);
    }
    else
    {
        float4 s = Source.Sample(LinearClamp, input.Uv);
        if (mode == ModeLinearPremultiplied)
        {
            color = s;
        }
        else
        {
            float4 decoded = DecodeSource(s, mode);
            color = float4(decoded.rgb * decoded.a, decoded.a);
        }
    }

    return color * opacity;
}

struct PresentVertex
{
    float4 Position : SV_Position;
};

PresentVertex VSPresent(uint vertexId : SV_VertexID)
{
    // One oversized triangle covering the viewport: (-1, 1), (3, 1), (-1, -3).
    float2 unit = float2((vertexId << 1) & 2, vertexId & 2);
    PresentVertex output;
    output.Position = float4((unit * float2(2.0, -2.0)) + float2(-1.0, 1.0), 0.0, 1.0);
    return output;
}

// Soft-knee highlight curve (PresentToneMap in C#): identity up to the knee, then an exponential shoulder with slope 1 at
// the knee that approaches the headroom asymptotically. Headroom 1 (knee 1) is exactly a clamp to [0, 1].
float3 ToneMap(float3 x, float headroom, float knee)
{
    x = max(x, 0.0);
    float span = headroom - knee;
    float3 shoulder = span > 0.0 ? knee + span * (1.0 - exp(-(x - knee) / span)) : float3(knee, knee, knee);
    return Select3(x <= knee, x, shoulder);
}

float4 PSPresent(PresentVertex input) : SV_Target
{
    float4 c = Source.Load(int3(input.Position.xy, 0));
    uint mode = asuint(AxisVOpacityMode.w);
    float a = saturate(c.a);
    float3 straight = a > 0.0 ? c.rgb / a : float3(0.0, 0.0, 0.0);
    if (mode == PresentEncodeSrgb)
    {
        return float4(LinearToSrgb(ToneMap(straight, 1.0, 1.0)) * a, a);
    }

    // scRGB: 1.0 = SDR white in canvas units; the display shows SDR white at SdrWhiteNits = UvRect.x * 80 nits.
    return float4(ToneMap(straight, UvRect.y, UvRect.z) * (UvRect.x * a), a);
}
