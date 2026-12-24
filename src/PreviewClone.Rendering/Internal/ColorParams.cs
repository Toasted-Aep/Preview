using System.Numerics;
using System.Runtime.InteropServices;
using PreviewClone.Core.Color;
using PreviewClone.Core.Documents;

namespace PreviewClone.Rendering.Internal;

/// <summary>Stage bits of <see cref="ColorParams.Stages"/> (values match <c>ColorPipeline.hlsli</c>).</summary>
[Flags]
internal enum ColorStage : uint
{
    /// <summary>No stage: the colour pipeline is the identity.</summary>
    None = 0,

    /// <summary>Gain-map application (<see cref="GainMapMath"/>).</summary>
    GainMap = 1,

    /// <summary>Levels black / gamma / white.</summary>
    Levels = 2,

    /// <summary>Exposure in stops.</summary>
    Exposure = 4,

    /// <summary>Temperature / tint white-balance gains.</summary>
    WhiteBalance = 8,

    /// <summary>Highlights / shadows curve.</summary>
    HighlightsShadows = 16,

    /// <summary>Contrast curve.</summary>
    Contrast = 32,

    /// <summary>Saturation.</summary>
    Saturation = 64,

    /// <summary>Sepia mix.</summary>
    Sepia = 128,

    /// <summary>3×3 unsharp mask.</summary>
    Sharpen = 256,

    /// <summary>OKLCH dark appearance mapping.</summary>
    DarkAppearance = 512,

    /// <summary>Mix the dark appearance with the original by the photo mask.</summary>
    PhotoMask = 1024,

    /// <summary>Modifier: the levels gamma is exactly 1 (skip the power function, as the CPU reference does).</summary>
    LevelsGammaIsOne = 2048,
}

/// <summary>
/// The colour pipeline parameters shared by the composite pixel shader (root CBV <c>b1</c>) and the bake compute shader
/// (<c>ColorParams</c> in <c>ColorPipeline.hlsli</c>; 12 × 16 bytes).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct ColorParams
{
    /// <summary>The size of the structure in bytes.</summary>
    public const int SizeInBytes = 192;

    /// <summary>The stage bits (<see cref="ColorStage"/>).</summary>
    public uint Stages;

    /// <summary>The gain-map texel layout (0 = RGB, 1 = gray in R).</summary>
    public uint GainLayout;

    /// <summary>The gain-map width in texels.</summary>
    public uint GainWidth;

    /// <summary>The gain-map height in texels.</summary>
    public uint GainHeight;

    /// <summary>xy = source size, zw = 1 / size.</summary>
    public Vector4 SourceSize;

    /// <summary>xyz = GainMapMin (log2) per channel, w = gain-map weight.</summary>
    public Vector4 GainMin;

    /// <summary>xyz = GainMapMax (log2) per channel.</summary>
    public Vector4 GainMax;

    /// <summary>xyz = 1 / Gamma per channel.</summary>
    public Vector4 GainInvGamma;

    /// <summary>xyz = offset of the base rendition.</summary>
    public Vector4 GainOffsetBase;

    /// <summary>xyz = offset of the alternate rendition.</summary>
    public Vector4 GainOffsetAlt;

    /// <summary>x = black, y = 1 / gamma, z = white, w = range.</summary>
    public Vector4 Levels;

    /// <summary>x = 2^exposure, y = contrast strength, z = highlight stops, w = shadow stops.</summary>
    public Vector4 Tone;

    /// <summary>xyz = white-balance gains, w = saturation.</summary>
    public Vector4 WhiteBalance;

    /// <summary>xyz = sepia tone, w = amount.</summary>
    public Vector4 Sepia;

    /// <summary>x = sharpen factor, y = PaperL, z = InkL, w = ChromaScale.</summary>
    public Vector4 SharpenDark;

    /// <summary>Gets the active stages.</summary>
    public readonly ColorStage ActiveStages => (ColorStage)Stages & ~ColorStage.LevelsGammaIsOne;

    /// <summary>Gets whether no stage is active (the tile can use the plain composite path).</summary>
    public readonly bool IsIdentity => ActiveStages == ColorStage.None;

    /// <summary>Gets whether the stage is active.</summary>
    /// <param name="stage">The stage.</param>
    /// <returns>Whether it is set.</returns>
    public readonly bool Has(ColorStage stage) => ((ColorStage)Stages & stage) == stage;
}

/// <summary>
/// Builds <see cref="ColorParams"/> from the Core descriptions, precomputing in double precision everything the CPU references
/// compute per image (white-balance gains, exposure multiplier, gain-map weight, rendition offsets) so the shaders evaluate the
/// same formulas as <see cref="AdjustmentMath"/>, <see cref="GainMapMath"/> and <see cref="DarkAppearanceMath"/>.
/// </summary>
internal static class ColorParamsBuilder
{
    /// <summary>Gain-map layout: RGB texels.</summary>
    public const uint GainLayoutRgb = 0;

    /// <summary>Gain-map layout: gray in the red channel.</summary>
    public const uint GainLayoutGray = 1;

    private static readonly LinearRgb SepiaTone = Normalize(new LinearRgb(1.0, 0.7, 0.4));

    /// <summary>Builds the parameters.</summary>
    /// <param name="sourceWidth">The source (tile or image) width.</param>
    /// <param name="sourceHeight">The source height.</param>
    /// <param name="adjustments">The adjustment stack, or <see langword="null"/>.</param>
    /// <param name="gainMap">The gain map covering the whole source, or <see langword="null"/>.</param>
    /// <param name="headroom">The display headroom the gain-map weight is computed for (≥ 1).</param>
    /// <param name="darkAppearance">The dark appearance parameters, or <see langword="null"/>.</param>
    /// <param name="hasPhotoMask">Whether a photo mask accompanies the dark appearance.</param>
    /// <returns>The parameters.</returns>
    public static ColorParams Create(
        int sourceWidth,
        int sourceHeight,
        GpuAdjustmentStack? adjustments,
        GainMapImage? gainMap,
        double headroom,
        DarkAppearanceParameters? darkAppearance,
        bool hasPhotoMask)
    {
        var p = new ColorParams
        {
            SourceSize = new Vector4(sourceWidth, sourceHeight, 1f / Math.Max(1, sourceWidth), 1f / Math.Max(1, sourceHeight)),
            GainInvGamma = Vector4.One,
            Levels = new Vector4(0f, 1f, 1f, 1f),
            Tone = new Vector4(1f, 0f, 0f, 0f),
            WhiteBalance = new Vector4(1f, 1f, 1f, 0f),
            SharpenDark = new Vector4(0f, 0f, 0f, 1f),
        };
        var stages = ColorStage.None;

        if (gainMap is not null)
        {
            var metadata = gainMap.Metadata;
            var weight = GainMapMath.Weight(double.IsFinite(headroom) ? headroom : 1.0, metadata);
            if (weight > 0 || !OffsetsCancel(metadata))
            {
                stages |= ColorStage.GainMap;
                var hdrBase = metadata.BaseRenditionIsHdr;
                p.GainLayout = gainMap.Map.Format == PixelFormatKind.Gray8 ? GainLayoutGray : GainLayoutRgb;
                p.GainWidth = (uint)gainMap.Map.Width;
                p.GainHeight = (uint)gainMap.Map.Height;
                p.GainMin = new Vector4((float)metadata.Red.GainMapMin, (float)metadata.Green.GainMapMin, (float)metadata.Blue.GainMapMin, (float)weight);
                p.GainMax = new Vector4((float)metadata.Red.GainMapMax, (float)metadata.Green.GainMapMax, (float)metadata.Blue.GainMapMax, 0f);
                p.GainInvGamma = new Vector4(InvGamma(metadata.Red), InvGamma(metadata.Green), InvGamma(metadata.Blue), 1f);
                p.GainOffsetBase = new Vector4(
                    (float)(hdrBase ? metadata.Red.OffsetHdr : metadata.Red.OffsetSdr),
                    (float)(hdrBase ? metadata.Green.OffsetHdr : metadata.Green.OffsetSdr),
                    (float)(hdrBase ? metadata.Blue.OffsetHdr : metadata.Blue.OffsetSdr),
                    0f);
                p.GainOffsetAlt = new Vector4(
                    (float)(hdrBase ? metadata.Red.OffsetSdr : metadata.Red.OffsetHdr),
                    (float)(hdrBase ? metadata.Green.OffsetSdr : metadata.Green.OffsetHdr),
                    (float)(hdrBase ? metadata.Blue.OffsetSdr : metadata.Blue.OffsetHdr),
                    0f);
            }
        }

        if (adjustments is not null && !adjustments.IsIdentity)
        {
            stages |= AddAdjustments(ref p, adjustments);
        }

        if (darkAppearance is not null)
        {
            stages |= ColorStage.DarkAppearance;
            if (hasPhotoMask)
            {
                stages |= ColorStage.PhotoMask;
            }

            p.SharpenDark.Y = (float)darkAppearance.PaperL;
            p.SharpenDark.Z = (float)darkAppearance.InkL;
            p.SharpenDark.W = (float)darkAppearance.ChromaScale;
        }

        p.Stages = (uint)stages;
        return p;
    }

    /// <summary>Gets whether the base and alternate offsets cancel (weight 0 is then an exact identity).</summary>
    /// <param name="metadata">The metadata.</param>
    /// <returns>Whether every channel has equal SDR and HDR offsets.</returns>
    public static bool OffsetsCancel(GainMapMetadata metadata)
        => metadata.Red.OffsetSdr == metadata.Red.OffsetHdr
           && metadata.Green.OffsetSdr == metadata.Green.OffsetHdr
           && metadata.Blue.OffsetSdr == metadata.Blue.OffsetHdr;

    private static ColorStage AddAdjustments(ref ColorParams p, GpuAdjustmentStack s)
    {
        var stages = ColorStage.None;
        if (!(s.LevelsBlack == 0f && s.LevelsGamma == 1f && s.LevelsWhite == 1f))
        {
            stages |= ColorStage.Levels;
            var range = Math.Max((double)s.LevelsWhite - s.LevelsBlack, 1.0 / 1024.0);
            var gamma = Math.Clamp(float.IsNaN(s.LevelsGamma) ? 1.0 : s.LevelsGamma, 0.01, 100.0);
            if (gamma == 1.0)
            {
                stages |= ColorStage.LevelsGammaIsOne;
            }

            p.Levels = new Vector4(s.LevelsBlack, (float)(1.0 / gamma), s.LevelsWhite, (float)range);
        }

        if (s.Exposure != 0f)
        {
            stages |= ColorStage.Exposure;
            p.Tone.X = (float)Math.Pow(2.0, s.Exposure);
        }

        if (s.Temperature != 0f || s.Tint != 0f)
        {
            stages |= ColorStage.WhiteBalance;
            var gains = AdjustmentMath.WhiteBalanceGains(s.Temperature, s.Tint);
            p.WhiteBalance.X = (float)gains.R;
            p.WhiteBalance.Y = (float)gains.G;
            p.WhiteBalance.Z = (float)gains.B;
        }

        if (s.Highlights != 0f || s.Shadows != 0f)
        {
            stages |= ColorStage.HighlightsShadows;
            p.Tone.Z = (float)(AdjustmentMath.HighlightStops * s.Highlights);
            p.Tone.W = (float)(AdjustmentMath.ShadowStops * s.Shadows);
        }

        if (s.Contrast != 0f)
        {
            stages |= ColorStage.Contrast;
            p.Tone.Y = (float)(Math.Clamp(s.Contrast, -1f, 1f) * AdjustmentMath.ContrastStrength);
        }

        if (s.Saturation != 0f)
        {
            stages |= ColorStage.Saturation;
            p.WhiteBalance.W = s.Saturation;
        }

        if (s.Sepia != 0f)
        {
            stages |= ColorStage.Sepia;
            p.Sepia = new Vector4((float)SepiaTone.R, (float)SepiaTone.G, (float)SepiaTone.B, s.Sepia);
        }

        if (s.Sharpness != 0f)
        {
            stages |= ColorStage.Sharpen;
            p.SharpenDark.X = (float)(AdjustmentMath.SharpenGain * s.Sharpness);
        }

        return stages;
    }

    private static float InvGamma(GainMapChannel channel) => channel.Gamma == 1.0 ? 1f : (float)(1.0 / channel.Gamma);

    private static LinearRgb Normalize(LinearRgb c) => c * (1.0 / c.Luminance);
}
