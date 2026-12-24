// Dark-aware highlight screen compositing (M2-DESIGN section 3; Core CanvasHighlightLayer / CanvasHighlightMath).
//
// Pass 1 (VSMask/PSMask): every convex quad of one group is rasterised as its pixel bounding box (+1 px); the pixel shader
// tests the 16 samples of CanvasHighlightMath.SampleOffsets against the quad's four edges and writes the sample mask into an
// R16_UINT target with the logic op OR, so overlapping and abutting quads of one highlight form an exact per-sample union.
// Pass 2 (VSRect/PSScreen): one rectangle per highlight item reads the coverage mask and a copy of the composited canvas and
// writes the display-referred screen blend 1 - (1 - page) * (1 - colour * alpha * coverage) back into the canvas.

cbuffer DrawConstants : register(b0)
{
    float4 Rect;        // Pass 2: the item rectangle in canvas pixels (x0, y0, x1, y1).
    float4 Source;      // Pass 2: sRGB-encoded colour * alpha (rgb).
    float2 CanvasSize;  // The canvas size in pixels.
    uint FirstQuad;     // Pass 1: the first quad of the group in Quads.
    uint Reserved;
};

struct HighlightQuad
{
    float2 P0;
    float2 P1;
    float2 P2;
    float2 P3;
};

StructuredBuffer<HighlightQuad> Quads : register(t0);
Texture2D<uint> CoverageMask : register(t1);
Texture2D<float4> CanvasCopy : register(t2);

// The Direct3D 16x sample pattern moved by 1/32 px: ((x + 0.5) / 16, (y + 0.5) / 16). Must match CanvasHighlightMath.
static const float2 kOffsets[16] =
{
    float2(1.5, 1.5) / 16.0, float2(-0.5, -2.5) / 16.0, float2(-2.5, 2.5) / 16.0, float2(4.5, -0.5) / 16.0,
    float2(-4.5, -1.5) / 16.0, float2(2.5, 5.5) / 16.0, float2(5.5, 3.5) / 16.0, float2(3.5, -4.5) / 16.0,
    float2(-1.5, 6.5) / 16.0, float2(0.5, -6.5) / 16.0, float2(-3.5, -5.5) / 16.0, float2(-5.5, 4.5) / 16.0,
    float2(-7.5, 0.5) / 16.0, float2(7.5, -3.5) / 16.0, float2(6.5, 7.5) / 16.0, float2(-6.5, -7.5) / 16.0,
};

float4 PixelToClip(float2 p)
{
    return float4((p.x / CanvasSize.x) * 2.0 - 1.0, 1.0 - (p.y / CanvasSize.y) * 2.0, 0.0, 1.0);
}

struct MaskVertex
{
    float4 Position : SV_Position;
    nointerpolation uint QuadIndex : QUADINDEX;
};

MaskVertex VSMask(uint vertexId : SV_VertexID, uint instanceId : SV_InstanceID)
{
    uint index = FirstQuad + instanceId;
    HighlightQuad q = Quads[index];
    float2 lo = floor(min(min(q.P0, q.P1), min(q.P2, q.P3))) - 1.0;
    float2 hi = ceil(max(max(q.P0, q.P1), max(q.P2, q.P3))) + 1.0;
    lo = clamp(lo, 0.0, CanvasSize);
    hi = clamp(hi, 0.0, CanvasSize);
    float2 corner = float2((vertexId & 1) != 0 ? hi.x : lo.x, (vertexId & 2) != 0 ? hi.y : lo.y);
    MaskVertex output;
    output.Position = PixelToClip(corner);
    output.QuadIndex = index;
    return output;
}

float Edge(float2 a, float2 b, float2 p)
{
    return (b.x - a.x) * (p.y - a.y) - (b.y - a.y) * (p.x - a.x);
}

uint PSMask(MaskVertex input) : SV_Target
{
    HighlightQuad q = Quads[input.QuadIndex];
    float area2 = (q.P0.x * q.P1.y - q.P1.x * q.P0.y) + (q.P1.x * q.P2.y - q.P2.x * q.P1.y)
                + (q.P2.x * q.P3.y - q.P3.x * q.P2.y) + (q.P3.x * q.P0.y - q.P0.x * q.P3.y);
    if (abs(area2) < 1e-12)
    {
        discard;
    }

    float sign = area2 > 0.0 ? 1.0 : -1.0;
    uint mask = 0;
    [unroll]
    for (uint s = 0; s < 16; s++)
    {
        float2 p = input.Position.xy + kOffsets[s];
        bool inside = Edge(q.P0, q.P1, p) * sign >= 0.0
                   && Edge(q.P1, q.P2, p) * sign >= 0.0
                   && Edge(q.P2, q.P3, p) * sign >= 0.0
                   && Edge(q.P3, q.P0, p) * sign >= 0.0;
        mask |= inside ? (1u << s) : 0u;
    }

    if (mask == 0)
    {
        discard;
    }

    return mask;
}

float4 VSRect(uint vertexId : SV_VertexID) : SV_Position
{
    float2 corner = float2((vertexId & 1) != 0 ? Rect.z : Rect.x, (vertexId & 2) != 0 ? Rect.w : Rect.y);
    return PixelToClip(corner);
}

float3 Pick(bool3 condition, float3 whenTrue, float3 whenFalse)
{
    return float3(condition.x ? whenTrue.x : whenFalse.x, condition.y ? whenTrue.y : whenFalse.y, condition.z ? whenTrue.z : whenFalse.z);
}

// Both helpers take values in [0, 1] (the page is clamped to SDR white before encoding).
float3 LinearToSrgb(float3 c)
{
    return Pick(c <= 0.0031308, c * 12.92, 1.055 * pow(max(c, 0.0031308), 1.0 / 2.4) - 0.055);
}

float3 SrgbToLinear(float3 c)
{
    return Pick(c <= 0.04045, c / 12.92, pow((max(c, 0.04045) + 0.055) / 1.055, 2.4));
}

float4 PSScreen(float4 position : SV_Position) : SV_Target
{
    int2 pixel = int2(position.xy);
    uint mask = CoverageMask.Load(int3(pixel, 0)) & 0xFFFFu;
    float4 page = CanvasCopy.Load(int3(pixel, 0));
    if (mask == 0 || !(page.a > 0.0))
    {
        discard;
    }

    float coverage = countbits(mask) / 16.0;
    float3 linearPage = page.rgb / page.a;
    float3 baseValue = saturate(linearPage);
    float3 excess = linearPage - baseValue;
    float3 encoded = LinearToSrgb(baseValue);
    float3 k = saturate(Source.rgb * coverage);
    float3 screened = 1.0 - (1.0 - encoded) * (1.0 - k);
    return float4((SrgbToLinear(screened) + excess) * page.a, page.a);
}
