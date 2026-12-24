// Preview Clone - Milestone 2 colour pipeline library (included by Canvas.hlsl and ImageCompute.hlsl).
//
// Every function here is a port of a Core CPU reference and is tested against it on WARP:
//   sRGB transfer            PreviewClone.Core.Color.ColorSpaces (exact IEC 61966-2-1, sign-symmetric, extended past 1)
//   gain maps                PreviewClone.Core.Color.GainMapMath (ISO 21496-1 / Ultra HDR, log2 metadata)
//   adjustments              PreviewClone.Core.Color.AdjustmentMath (linear light, nothing clamps above 1.0)
//   dark appearance          PreviewClone.Core.Color.DarkAppearanceMath (OKLCH lightness inversion, gamut-fitted chroma)
// Pipeline order (M2-DESIGN sections 1, 3 and 5): decode -> gain map -> sharpen -> levels -> exposure -> white balance ->
// highlights/shadows -> contrast -> saturation -> sepia -> dark appearance (mixed with the original by the photo mask).

#ifndef PREVIEWCLONE_COLOR_PIPELINE_HLSLI
#define PREVIEWCLONE_COLOR_PIPELINE_HLSLI

// Source decode modes (values match CompositeMode in C#).
static const uint ModeBgraPremultipliedSrgb = 0; // 8-bit BGRA, sRGB-encoded, premultiplied alpha
static const uint ModeBgraStraightSrgb = 1;      // 8-bit BGRA or 16-bit RGBA, sRGB-encoded, straight alpha
static const uint ModeLinearPremultiplied = 2;   // FP16/FP32 linear scRGB, premultiplied alpha
static const uint ModeGraySrgb = 3;              // 8-bit or 16-bit gray (R channel), sRGB-encoded, opaque
static const uint ModeSolid = 4;                 // SolidColor (composite pass only)

// Stage bits of ColorParams.Flags.x (values match ColorStage in C#).
static const uint StageGainMap = 1u;
static const uint StageLevels = 2u;
static const uint StageExposure = 4u;
static const uint StageWhiteBalance = 8u;
static const uint StageHighlightsShadows = 16u;
static const uint StageContrast = 32u;
static const uint StageSaturation = 64u;
static const uint StageSepia = 128u;
static const uint StageSharpen = 256u;
static const uint StageDarkAppearance = 512u;
static const uint StagePhotoMask = 1024u;
static const uint StageLevelsGammaIsOne = 2048u;

// Gain-map texel layouts (ColorParams.Flags.y).
static const uint GainLayoutRgb = 0u;
static const uint GainLayoutGray = 1u;

static const float3 Rec709Luma = float3(0.2126, 0.7152, 0.0722);
static const float MidGray = 0.18;
static const float GamutTolerance = 2e-6;

// The per-draw / per-bake colour parameters, precomputed in double precision by ColorParamsBuilder (C#). 12 float4.
struct ColorParams
{
    uint4 Flags;            // x = stage bits, y = gain layout, z = gain map width, w = gain map height
    float4 SourceSize;      // xy = source size in texels, zw = 1 / size
    float4 GainMin;         // xyz = GainMapMin (log2) per channel, w = gain-map weight for the current headroom
    float4 GainMax;         // xyz = GainMapMax (log2) per channel
    float4 GainInvGamma;    // xyz = 1 / Gamma per channel (exactly 1 when Gamma is 1)
    float4 GainOffsetBase;  // xyz = offset of the base rendition (OffsetSdr for an SDR base)
    float4 GainOffsetAlt;   // xyz = offset of the alternate rendition
    float4 Levels;          // x = black (encoded), y = 1 / gamma, z = white (encoded), w = range max(white - black, 1/1024)
    float4 Tone;            // x = 2^exposure, y = contrast * ContrastStrength (clamped), z = highlights, w = shadows
    float4 WhiteBalance;    // xyz = luminance-normalised white-balance gains, w = saturation
    float4 Sepia;           // xyz = luminance-normalised sepia tone, w = amount
    float4 SharpenDark;     // x = SharpenGain * amount, y = PaperL, z = InkL, w = ChromaScale
};

// ------------------------------------------------------------------ transfer functions

// Component-wise select (HLSL 2021 only allows scalar conditions in the ternary operator).
float3 Select3(bool3 condition, float3 whenTrue, float3 whenFalse)
{
    return float3(
        condition.x ? whenTrue.x : whenFalse.x,
        condition.y ? whenTrue.y : whenFalse.y,
        condition.z ? whenTrue.z : whenFalse.z);
}

float3 SrgbToLinear(float3 c)
{
    float3 a = abs(c);
    float3 lo = a / 12.92;
    float3 hi = pow((a + 0.055) / 1.055, 2.4);
    float3 l = Select3(a <= 0.04045, lo, hi);
    return Select3(c < 0.0, -l, l);
}

float SrgbToLinear1(float c)
{
    return SrgbToLinear(float3(c, c, c)).x;
}

float3 LinearToSrgb(float3 c)
{
    float3 a = abs(c);
    float3 lo = a * 12.92;
    float3 hi = 1.055 * pow(a, 1.0 / 2.4) - 0.055;
    float3 e = Select3(a <= 0.0031308, lo, hi);
    return Select3(c < 0.0, -e, e);
}

float LinearToSrgb1(float c)
{
    return LinearToSrgb(float3(c, c, c)).x;
}

// Decodes one fetched source texel to straight-alpha linear RGB (xyz) and alpha (w), like Core's PixelRows.Read.
float4 DecodeSource(float4 s, uint mode)
{
    if (mode == ModeBgraPremultipliedSrgb)
    {
        float a = s.a;
        float3 straight = a > 0.0 ? saturate(s.rgb / a) : float3(0.0, 0.0, 0.0);
        return float4(SrgbToLinear(straight), a);
    }

    if (mode == ModeBgraStraightSrgb)
    {
        return float4(SrgbToLinear(s.rgb), s.a);
    }

    if (mode == ModeGraySrgb)
    {
        return float4(SrgbToLinear(s.rrr), 1.0);
    }

    precise float a = s.a;
    if (a > 0.0 && a != 1.0)
    {
        precise float k = 1.0 / a;
        return float4(s.rgb * k, a);
    }

    return float4(s.rgb, a);
}

// ------------------------------------------------------------------ gain maps (GainMapMath)

float3 GainTexel(Texture2D<float4> map, int2 p, uint4 flags)
{
    int2 size = int2(flags.zw);
    p = clamp(p, int2(0, 0), size - 1);
    float4 t = map.Load(int3(p, 0));
    return flags.y == GainLayoutGray ? t.rrr : t.rgb;
}

// Bilinear gain sample at a continuous base-image position: basePixel is (x + 0.5, y + 0.5) of the base pixel and
// baseSize the base image size, so the map position is basePixel * mapSize / baseSize - 0.5 (GainMapMath.Sample).
float3 SampleGainMap(Texture2D<float4> map, float2 basePixel, float2 baseSize, uint4 flags)
{
    float2 pos = (basePixel * float2(flags.zw)) / baseSize - 0.5;
    float2 f0 = floor(pos);
    float2 fr = pos - f0;
    int2 i0 = int2(f0);
    float3 c00 = GainTexel(map, i0, flags);
    float3 c10 = GainTexel(map, i0 + int2(1, 0), flags);
    float3 c01 = GainTexel(map, i0 + int2(0, 1), flags);
    float3 c11 = GainTexel(map, i0 + int2(1, 1), flags);
    return lerp(lerp(c00, c10, fr.x), lerp(c01, c11, fr.x), fr.y);
}

float3 ApplyGainMap(float3 linearBase, float3 gain, ColorParams p)
{
    float3 g = saturate(gain);
    float3 recovery = Select3(p.GainInvGamma.xyz == 1.0, g, pow(g, p.GainInvGamma.xyz));
    float3 logBoost = p.GainMin.xyz * (1.0 - recovery) + p.GainMax.xyz * recovery;
    return (linearBase + p.GainOffsetBase.xyz) * exp2(logBoost * p.GainMin.w) - p.GainOffsetAlt.xyz;
}

// ------------------------------------------------------------------ adjustments (AdjustmentMath)

float Luminance(float3 c)
{
    return dot(c, Rec709Luma);
}

float SmoothStepRef(float edge0, float edge1, float x)
{
    float t = saturate((x - edge0) / (edge1 - edge0));
    return t * t * (3.0 - 2.0 * t);
}

float3 ApplyLevels(float3 c, ColorParams p)
{
    float3 t = (LinearToSrgb(c) - p.Levels.x) / p.Levels.w;
    float3 shaped = (p.Flags.x & StageLevelsGammaIsOne) != 0 ? t : pow(max(t, 0.0), p.Levels.y);
    float3 l = SrgbToLinear(shaped);
    return Select3(t > 0.0, l, float3(0.0, 0.0, 0.0));
}

float3 ApplyHighlightsShadows(float3 c, float highlights, float shadows)
{
    float y = Luminance(c);
    if (!(y > 0.0))
    {
        return c;
    }

    float e = log2(y / MidGray);
    float wh = SmoothStepRef(0.0, log2(1.0 / MidGray), e);
    float ws = 1.0 - SmoothStepRef(log2(0.02 / MidGray), 0.0, e);
    return c * exp2(highlights * wh + shadows * ws);
}

float ContrastCurve(float encoded, float ck)
{
    if (encoded > 1.0)
    {
        return 1.0 + (1.0 - ck) * (encoded - 1.0);
    }

    float q = max(0.0, encoded);
    return q + ck * q * (1.0 - q) * (2.0 * q - 1.0);
}

float3 ApplyContrast(float3 c, float ck)
{
    float y = Luminance(c);
    if (!(y > 0.0))
    {
        return c;
    }

    float y2 = SrgbToLinear1(ContrastCurve(LinearToSrgb1(y), ck));
    return c * (y2 / y);
}

float3 ApplySharpen(float3 center, float3 blurred, ColorParams p)
{
    return center + (center - blurred) * p.SharpenDark.x;
}

// Levels -> exposure -> white balance -> highlights/shadows -> contrast -> saturation -> sepia.
float3 ApplyPointOperations(float3 c, ColorParams p)
{
    uint stages = p.Flags.x;
    if ((stages & StageLevels) != 0)
    {
        c = ApplyLevels(c, p);
    }

    if ((stages & StageExposure) != 0)
    {
        c *= p.Tone.x;
    }

    if ((stages & StageWhiteBalance) != 0)
    {
        c *= p.WhiteBalance.xyz;
    }

    if ((stages & StageHighlightsShadows) != 0)
    {
        c = ApplyHighlightsShadows(c, p.Tone.z, p.Tone.w);
    }

    if ((stages & StageContrast) != 0)
    {
        c = ApplyContrast(c, p.Tone.y);
    }

    if ((stages & StageSaturation) != 0)
    {
        float y = Luminance(c);
        c = y + (c - y) * (1.0 + p.WhiteBalance.w);
    }

    if ((stages & StageSepia) != 0)
    {
        c = lerp(c, p.Sepia.xyz * Luminance(c), p.Sepia.w);
    }

    return c;
}

// ------------------------------------------------------------------ dark appearance (OKLab / OKLCH)

float3 SignedCbrt(float3 x)
{
    return sign(x) * pow(abs(x), 1.0 / 3.0);
}

float3 LinearSrgbToOkLab(float3 c)
{
    float3 lms = float3(
        0.4122214708 * c.r + 0.5363325363 * c.g + 0.0514459929 * c.b,
        0.2119034982 * c.r + 0.6806995451 * c.g + 0.1073969566 * c.b,
        0.0883024619 * c.r + 0.2817188376 * c.g + 0.6299787005 * c.b);
    float3 q = SignedCbrt(lms);
    return float3(
        0.2104542553 * q.x + 0.7936177850 * q.y - 0.0040720468 * q.z,
        1.9779984951 * q.x - 2.4285922050 * q.y + 0.4505937099 * q.z,
        0.0259040371 * q.x + 0.7827717662 * q.y - 0.8086757660 * q.z);
}

float3 OkLabToLinearSrgb(float3 lab)
{
    float l_ = lab.x + 0.3963377774 * lab.y + 0.2158037573 * lab.z;
    float m_ = lab.x - 0.1055613458 * lab.y - 0.0638541728 * lab.z;
    float s_ = lab.x - 0.0894841775 * lab.y - 1.2914855480 * lab.z;
    float l = l_ * l_ * l_;
    float m = m_ * m_ * m_;
    float s = s_ * s_ * s_;
    return float3(
        4.0767416621 * l - 3.3077115913 * m + 0.2309699292 * s,
        -1.2684380046 * l + 2.6097574011 * m - 0.3413193965 * s,
        -0.0041960863 * l - 0.7034186147 * m + 1.7076147010 * s);
}

bool IsInSrgbGamut(float3 c)
{
    return all(c >= -GamutTolerance) && all(c <= 1.0 + GamutTolerance);
}

// DarkAppearanceMath.Map(LinearRgb): L' = PaperL + (InkL - PaperL)(1 - L), chroma scaled then fitted into sRGB by
// bisection at constant L and hue (ColorSpaces.FitChromaToSrgbGamut), result clamped to [0, 1].
float3 DarkAppearanceMap(float3 c, ColorParams p)
{
    float3 lab = LinearSrgbToOkLab(c);
    float chroma = length(lab.yz);
    float2 hue = chroma > 1e-12 ? lab.yz / chroma : float2(1.0, 0.0);
    float l = saturate(lab.x);
    float mappedL = saturate(p.SharpenDark.y + (p.SharpenDark.z - p.SharpenDark.y) * (1.0 - l));
    float mappedC = chroma * p.SharpenDark.w;
    if (mappedL <= 0.0 || mappedL >= 1.0 || !(mappedC > 0.0))
    {
        mappedC = 0.0;
    }
    else if (!IsInSrgbGamut(OkLabToLinearSrgb(float3(mappedL, mappedC * hue))))
    {
        float lo = 0.0;
        float hi = mappedC;
        [loop]
        for (int i = 0; i < 24; i++)
        {
            float mid = 0.5 * (lo + hi);
            if (IsInSrgbGamut(OkLabToLinearSrgb(float3(mappedL, mid * hue))))
            {
                lo = mid;
            }
            else
            {
                hi = mid;
            }
        }

        mappedC = lo;
    }

    return saturate(OkLabToLinearSrgb(float3(mappedL, mappedC * hue)));
}

#endif
