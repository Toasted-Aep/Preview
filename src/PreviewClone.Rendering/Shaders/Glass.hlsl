// Preview Clone - Liquid Glass pass (M2-DESIGN §2), compiled at runtime with DXC to Shader Model 6.0 DXIL.
//
// Root signature (built in C# by GlassPipeline):
//   b0          8 root constants (DrawConstants below)
//   t0          primary source SRV (descriptor table, pixel stage)
//   t1          secondary source SRV (descriptor table, pixel stage; null SRV when unused)
//   t2          per-capsule luminance SRV (descriptor table, pixel stage; null SRV when unused)
//   b1          root CBV with the frame's GlassFrame block (all stages)
//   s0          static linear/clamp sampler (pixel stage)
//
// The canvas is linear scRGB with premultiplied alpha (1.0 = SDR white). The pyramid textures hold region-relative texels:
// texel (x, y) of level k covers the canvas pixels Region.xy + [x, x + 1) * 2^k, and only the first Levels[k].xy texels of
// each texture are valid (taps are clamped to them, so stale texels from earlier frames are never read).
//
// Per frame: copy the region to level 0 -> dual-Kawase downsample to the needed depth -> upsample back to level 1 (the
// blur depth is continuous: the deepest up step blends two depths) -> per-capsule average luminance from a low level ->
// scroll-edge band -> one quad per capsule.

cbuffer DrawConstants : register(b0)
{
    // Quad passes: the quad in canvas pixels (x0, y0, x1, y1).
    float4 QuadRect;
    // x = source level, y = capsule index, z = asuint(blend factor) of the up pass.
    uint4 DrawParams;
};

#define MAX_CAPSULES 64
#define LEVEL_COUNT 6

cbuffer GlassFrame : register(b1)
{
    // xy = region origin (canvas px), zw = region size (px).
    float4 Region;
    // xy = canvas size (px), zw = 1 / canvas size.
    float4 CanvasSize;
    // x = intensity, y = clarity (share of the sharp level-0 sample), z = tint amount, w = refraction depth (x bevel width).
    float4 Look;
    // x = physical pixels per DIP, y = dark theme (0 or 1), z = scroll-edge factor, w = toolbar band height (px).
    float4 Look2;
    // x = band fade below the toolbar (px), y = dispersion (IOR spread), z = luminance level, w = unused.
    float4 Look3;
    // rgb = linear accent colour, w = capsule shadow opacity.
    float4 Accent;
    // Per level: xy = valid size (texels), zw = 1 / texture size (texels).
    float4 Levels[LEVEL_COUNT];
    // Per capsule: x0, y0, x1, y1 in canvas pixels.
    float4 CapsuleRects[MAX_CAPSULES];
    // Per capsule: x = corner radius (px), y = accent filled (0 or 1), z = bevel width (px), w = refraction scale.
    float4 CapsuleShapes[MAX_CAPSULES];
};

Texture2D<float4> Primary : register(t0);
Texture2D<float4> Secondary : register(t1);
Texture2D<float> CapsuleLuminance : register(t2);
SamplerState LinearClamp : register(s0);

static const float3 LumaWeights = float3(0.2126, 0.7152, 0.0722);   // Rec.709, linear light
static const float Ior = 1.5;                                        // crown glass
static const float RefractionSlope = 2.0;                            // bevel slope at the rim (x^2 profile)
static const float3 LightGlassTint = float3(0.93, 0.93, 0.945);      // ~#F7F7F9
static const float3 DarkGlassTint = float3(0.011, 0.011, 0.0135);    // ~#1B1B1E
static const float3 LightBandTint = float3(0.84, 0.84, 0.85);        // ~#ECECEC, the light canvas backdrop
static const float3 DarkBandTint = float3(0.013, 0.013, 0.013);      // ~#1E1E1E, the dark canvas backdrop
static const float BandBlurOpacity = 0.9;
// Tint strength at full band opacity. The dark theme needs much more: blending is linear, so a 0.4 dark tint over a white page
// still reads as light grey and the white title/caption text in the toolbar row became unreadable (integration screenshots).
// 0.85 keeps white chrome text at about 4.5:1 over white content; the light theme keeps black text legible over dark content.
static const float LightBandTintOpacity = 0.5;
static const float DarkBandTintOpacity = 0.85;
// The band is at full opacity over this share of the toolbar row (where the title, subtitle and capsules sit), then fades.
static const float BandFullShare = 0.7;
static const float2 KeyLight = float2(-0.6, -0.8);                   // top-left key light (unit vector, y down)

struct QuadVertex
{
    float4 Position : SV_Position;
};

// ------------------------------------------------------------------ helpers

float Luma(float3 rgb)
{
    return dot(rgb, LumaWeights);
}

// Region-relative texel coordinates of a canvas position at a pyramid level.
float2 CanvasToLevel(float2 canvasPosition, uint level)
{
    return (canvasPosition - Region.xy) / (float)(1u << level);
}

// Bilinear tap at a texel coordinate of a level, clamped to the level's valid texels.
float4 Tap(Texture2D<float4> source, uint level, float2 texel)
{
    float4 info = Levels[level];
    float2 t = clamp(texel, 0.5, max(info.xy - 0.5, 0.5));
    return source.SampleLevel(LinearClamp, t * info.zw, 0.0);
}

// Signed distance to a rounded box centred at the origin (half size b, corner radius r); negative inside.
float RoundedBoxSdf(float2 p, float2 b, float r)
{
    float2 q = abs(p) - b + r;
    return length(max(q, 0.0)) + min(max(q.x, q.y), 0.0) - r;
}

// Snell refraction of a straight-down view ray entering the glass through a surface with normal n (z up), returned as the
// lateral displacement per unit of glass thickness (it points inward, toward the thicker part of the lens).
float2 RefractionOffset(float3 n, float ior)
{
    float3 t = refract(float3(0.0, 0.0, -1.0), n, 1.0 / ior);
    return t.xy / max(-t.z, 0.2);
}

// ------------------------------------------------------------------ vertex shaders

QuadVertex VSFullscreen(uint vertexId : SV_VertexID)
{
    float2 unit = float2((vertexId << 1) & 2, vertexId & 2);
    QuadVertex output;
    output.Position = float4((unit * float2(2.0, -2.0)) + float2(-1.0, 1.0), 0.0, 1.0);
    return output;
}

QuadVertex VSQuad(uint vertexId : SV_VertexID)
{
    // Triangle strip: 0 = (0,0), 1 = (1,0), 2 = (0,1), 3 = (1,1).
    float2 unit = float2(vertexId & 1, vertexId >> 1);
    float2 pixel = lerp(QuadRect.xy, QuadRect.zw, unit);
    QuadVertex output;
    output.Position = float4((pixel * CanvasSize.zw * float2(2.0, -2.0)) + float2(-1.0, 1.0), 0.0, 1.0);
    return output;
}

// ------------------------------------------------------------------ pyramid

// Dual-Kawase downsample: level DrawParams.x -> DrawParams.x + 1 (centre x4 plus four diagonal bilinear taps, / 8).
float4 PSDown(float4 position : SV_Position) : SV_Target
{
    uint source = DrawParams.x;
    float2 c = position.xy * 2.0;
    float4 sum = Tap(Primary, source, c) * 4.0;
    sum += Tap(Primary, source, c + float2(-1.0, -1.0));
    sum += Tap(Primary, source, c + float2(1.0, -1.0));
    sum += Tap(Primary, source, c + float2(-1.0, 1.0));
    sum += Tap(Primary, source, c + float2(1.0, 1.0));
    return sum * 0.125;
}

// Dual-Kawase upsample: level DrawParams.x -> DrawParams.x - 1 (four axis taps x1 plus four diagonal taps x2, / 12), blended
// with the same level's downsample (Secondary) by asfloat(DrawParams.z): 1 = pure upsample, f < 1 mixes two blur depths.
float4 PSUp(float4 position : SV_Position) : SV_Target
{
    uint source = DrawParams.x;
    float2 s = position.xy * 0.5;
    float4 sum = Tap(Primary, source, s + float2(-1.0, 0.0));
    sum += Tap(Primary, source, s + float2(1.0, 0.0));
    sum += Tap(Primary, source, s + float2(0.0, -1.0));
    sum += Tap(Primary, source, s + float2(0.0, 1.0));
    sum += 2.0 * Tap(Primary, source, s + float2(-0.5, -0.5));
    sum += 2.0 * Tap(Primary, source, s + float2(0.5, -0.5));
    sum += 2.0 * Tap(Primary, source, s + float2(-0.5, 0.5));
    sum += 2.0 * Tap(Primary, source, s + float2(0.5, 0.5));
    float4 detail = Secondary.Load(int3(position.xy, 0));
    return lerp(detail, sum / 12.0, asfloat(DrawParams.z));
}

// ------------------------------------------------------------------ scroll-edge separation band

// A soft blur + tint gradient under the toolbar row whose opacity is the scroll-edge factor (0 at scroll offset 0, 1 from
// 24 DIP). Premultiplied output over the canvas: result = blend(canvas, blurred, tint).
// The band opacity at a canvas row: the scroll-edge factor, full over the top 70 % of the toolbar row, easing to 0 at the
// end of the fade below it.
float BandFactor(float y)
{
    float band = Look2.w;
    return Look2.z * (1.0 - smoothstep(band * BandFullShare, band + Look3.x, y));
}

// The band's premultiplied contribution at opacity f: rgba = blurShare * blurred + wTint * tint, keep = 1 - rgba.a for opaque
// content (the share of the original pixel that survives).
float4 BandLayer(float f, float4 blurred)
{
    float3 tint = lerp(LightBandTint, DarkBandTint, Look2.y);
    float wBlur = f * BandBlurOpacity;
    float wTint = f * lerp(LightBandTintOpacity, DarkBandTintOpacity, Look2.y);
    float blurShare = wBlur * (1.0 - wTint);
    return float4((blurShare * blurred.rgb) + (wTint * tint), (blurShare * blurred.a) + wTint);
}

float4 PSBand(QuadVertex input) : SV_Target
{
    float2 p = input.Position.xy;
    return BandLayer(BandFactor(p.y), Tap(Primary, 1, CanvasToLevel(p, 1)));
}

// ------------------------------------------------------------------ per-capsule luminance

// One texel per capsule: the mean Rec.709 luminance of an 8 x 4 grid over the capsule (clipped to the canvas), tapped from
// the low pyramid level Look3.z (each tap already averages a wide footprint), with the scroll-edge band applied exactly as the
// capsule sees it (GlassSample): the light band brightens saturated dark content a lot, and measuring the raw content made the
// App pick light icons on a visibly light capsule.
float PSLuminance(float4 position : SV_Position) : SV_Target
{
    uint index = min((uint)position.x, MAX_CAPSULES - 1);
    uint level = (uint)Look3.z;
    float4 rect = CapsuleRects[index];
    float2 lo = clamp(rect.xy, 0.0, CanvasSize.xy);
    float2 hi = clamp(rect.zw, 0.0, CanvasSize.xy);
    float sum = 0.0;
    [unroll]
    for (uint j = 0; j < 4; j++)
    {
        [unroll]
        for (uint i = 0; i < 8; i++)
        {
            float2 p = lerp(lo, hi, (float2(i, j) + 0.5) / float2(8.0, 4.0));
            float4 content = Tap(Primary, level, CanvasToLevel(p, level));
            float4 band = BandLayer(BandFactor(p.y), content);
            sum += Luma(band.rgb + (content.rgb * (1.0 - band.a)));
        }
    }

    return sum / 32.0;
}

// ------------------------------------------------------------------ capsule

// What the glass sees at a (refracted) canvas position: the blurred and sharp samples mixed by the clarity, then the
// scroll-edge band applied exactly as PSBand applies it to the canvas, so capsules refract the band-separated content.
float4 GlassSample(float2 canvasPosition)
{
    float4 blurred = Tap(Primary, 1, CanvasToLevel(canvasPosition, 1));
    float4 sharp = Tap(Secondary, 0, CanvasToLevel(canvasPosition, 0));
    float4 content = lerp(blurred, sharp, Look.y);
    float4 band = BandLayer(BandFactor(canvasPosition.y), blurred);
    return band + (content * (1.0 - band.a));
}

float4 PSCapsule(QuadVertex input) : SV_Target
{
    uint index = DrawParams.y;
    float4 rect = CapsuleRects[index];
    float4 shape = CapsuleShapes[index];
    float pxPerDip = Look2.x;
    float dark = Look2.y;

    float2 centre = (rect.xy + rect.zw) * 0.5;
    float2 halfSize = (rect.zw - rect.xy) * 0.5;
    float radius = shape.x;
    float bevel = max(shape.z, 1.0);
    float2 pixel = input.Position.xy;
    float2 p = pixel - centre;

    // 1. Rounded-box SDF with 1 px anti-aliasing, plus a soft drop shadow outside the capsule.
    float d = RoundedBoxSdf(p, halfSize, radius);
    float coverage = saturate(0.5 - d);
    float shadowDistance = RoundedBoxSdf(p - float2(0.0, pxPerDip), halfSize, radius);
    float shadow = Accent.w * (1.0 - smoothstep(-pxPerDip, 3.0 * pxPerDip, shadowDistance));
    if (coverage <= 0.0)
    {
        return float4(0.0, 0.0, 0.0, shadow);
    }

    // 2. Rim normal from the SDF gradient (central differences); quarter-circle bevel profile across the bevel width.
    float2 gradient = float2(
        RoundedBoxSdf(p + float2(0.5, 0.0), halfSize, radius) - RoundedBoxSdf(p - float2(0.5, 0.0), halfSize, radius),
        RoundedBoxSdf(p + float2(0.0, 0.5), halfSize, radius) - RoundedBoxSdf(p - float2(0.0, 0.5), halfSize, radius));
    float gradientLength = length(gradient);
    float2 n2 = gradientLength > 1e-5 ? gradient / gradientLength : float2(0.0, -1.0);
    float depth = max(-d, 0.0);
    float x = saturate(1.0 - (depth / bevel));            // 1 at the rim, 0 where the flat top starts
    float3 normal = float3(n2 * x, sqrt(saturate(1.0 - (x * x))));   // lighting normal (crisp Fresnel rim)

    // Refraction normal: a slope-limited bevel (slope 2 x^2) keeps the displacement monotonic across the bevel (max
    // d(offset)/d(depth) ~0.72 at thickness = bevel), so content is compressed toward the rim without folding over.
    float3 refractionNormal = normalize(float3(n2 * (RefractionSlope * x * x), 1.0));

    float3 colour;
    float alpha;
    if (shape.y > 0.5)
    {
        // 8. Accent-filled capsule: solid accent colour under the glass rim.
        colour = Accent.rgb;
        alpha = 1.0;
    }
    else
    {
        // 3./4. Snell displacement growing toward the rim, with a per-channel IOR spread (dispersion) inside the bevel.
        float thickness = Look.w * bevel * shape.w;
        float4 sampleG;
        float3 rgb;
        if (x > 0.0)
        {
            float2 offsetR = RefractionOffset(refractionNormal, Ior - Look3.y) * thickness;
            float2 offsetG = RefractionOffset(refractionNormal, Ior) * thickness;
            float2 offsetB = RefractionOffset(refractionNormal, Ior + Look3.y) * thickness;
            sampleG = GlassSample(pixel + offsetG);
            rgb = float3(GlassSample(pixel + offsetR).r, sampleG.g, GlassSample(pixel + offsetB).b);
        }
        else
        {
            // 5. The flat top: the blurred / sharp mix chosen by the intensity.
            sampleG = GlassSample(pixel);
            rgb = sampleG.rgb;
        }

        // 6. Adaptive tint from the average luminance under the capsule (low pyramid level, see PSLuminance): lighter glass
        //    over light content, darker over dark content; the dark theme biases toward dark glass.
        float lightness = smoothstep(0.04, 0.5, CapsuleLuminance.Load(int3(index, 0, 0)));
        float3 tint = lerp(DarkGlassTint, LightGlassTint, lightness * lerp(1.0, 0.45, dark));
        colour = lerp(rgb, tint * sampleG.a, saturate(Look.z * lerp(1.0, 1.6, dark)));   // dark glass is tinted harder
        alpha = sampleG.a;
    }

    // 7. Fresnel specular rim (Schlick, zero at normal incidence so the flat top keeps its colour) and a 1 px inner highlight,
    //    both brighter toward the top-left key light.
    float key = saturate(dot(n2, KeyLight));
    float fresnel = pow(1.0 - normal.z, 5.0);
    float rim = fresnel * (0.55 + (0.45 * key)) * lerp(0.85, 0.6, dark);
    float highlight = saturate(1.0 - (abs(depth - pxPerDip) / (0.75 * pxPerDip))) * (0.2 + (0.5 * key)) * lerp(0.55, 0.4, dark);
    float3 highlightColour = lerp(float3(1.0, 1.0, 1.0), float3(0.85, 0.85, 0.88), dark);
    colour = lerp(colour, highlightColour * alpha, saturate(rim + highlight));

    // Premultiplied "over": the glass replaces the canvas where it covers it; the shadow darkens the rest of the AA pixel.
    return float4(colour * coverage, (alpha * coverage) + (shadow * (1.0 - coverage)));
}
