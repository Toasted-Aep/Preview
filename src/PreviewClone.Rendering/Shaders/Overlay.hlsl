// Overlay pixels under the Liquid Glass pass (Core CanvasOverlayLayer): already rasterised, premultiplied sRGB-encoded
// pixels are composited 1:1 over a copy of the canvas and written back. The desktop compositor blends an overlay surface above
// the canvas in sRGB-encoded space on standard displays and in linear light on HDR displays; the shader does the same, so
// the part of the overlay drawn here and the part drawn above the canvas meet without a seam.

cbuffer DrawConstants : register(b0)
{
    float4 Rect;        // The drawn rectangle in canvas pixels (x0, y0, x1, y1).
    float2 CanvasSize;  // The canvas size in pixels.
    int2 Origin;        // The canvas pixel of the overlay's first texel.
    float Opacity;      // The layer opacity.
    uint BlendLinear;   // 1 = blend in linear light (HDR display).
    uint2 Reserved;
};

Texture2D<float4> OverlayPixels : register(t0);
Texture2D<float4> CanvasCopy : register(t1);   // The canvas under Rect; texel (0, 0) is Rect.xy.

float4 VSRect(uint vertexId : SV_VertexID) : SV_Position
{
    float2 p = float2((vertexId & 1) != 0 ? Rect.z : Rect.x, (vertexId & 2) != 0 ? Rect.w : Rect.y);
    return float4((p.x / CanvasSize.x) * 2.0 - 1.0, 1.0 - (p.y / CanvasSize.y) * 2.0, 0.0, 1.0);
}

float3 Pick(bool3 condition, float3 whenTrue, float3 whenFalse)
{
    return float3(condition.x ? whenTrue.x : whenFalse.x, condition.y ? whenTrue.y : whenFalse.y, condition.z ? whenTrue.z : whenFalse.z);
}

float3 LinearToSrgb(float3 c)
{
    return Pick(c <= 0.0031308, c * 12.92, 1.055 * pow(max(c, 0.0031308), 1.0 / 2.4) - 0.055);
}

float3 SrgbToLinear(float3 c)
{
    return Pick(c <= 0.04045, c / 12.92, pow((max(c, 0.04045) + 0.055) / 1.055, 2.4));
}

float4 PSOverlay(float4 position : SV_Position) : SV_Target
{
    int2 pixel = int2(position.xy);
    float4 source = OverlayPixels.Load(int3(pixel - Origin, 0)) * Opacity;
    if (!(source.a > 0.0))
    {
        discard;
    }

    float4 page = CanvasCopy.Load(int3(pixel - int2(Rect.xy), 0));
    float keep = page.a * (1.0 - source.a);
    float alpha = source.a + keep;
    float3 linearPage = page.a > 0.0 ? page.rgb / page.a : 0.0;
    float3 color = saturate(source.rgb / source.a);
    if (BlendLinear != 0)
    {
        return float4((SrgbToLinear(color) * source.a) + (linearPage * keep), alpha);
    }

    float3 baseValue = saturate(linearPage);
    float3 excess = linearPage - baseValue;
    float3 encoded = saturate(((color * source.a) + (LinearToSrgb(baseValue) * keep)) / alpha);
    return float4((SrgbToLinear(encoded) * alpha) + (excess * keep), alpha);
}
