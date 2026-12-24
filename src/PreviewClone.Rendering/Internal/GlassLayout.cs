using PreviewClone.Core.Abstractions.Rendering;

namespace PreviewClone.Rendering.Internal;

/// <summary>One capsule of a frame in physical canvas pixels, with its shape tuning.</summary>
/// <param name="Id">The capsule identifier.</param>
/// <param name="X0">The left edge (px).</param>
/// <param name="Y0">The top edge (px).</param>
/// <param name="X1">The right edge (px).</param>
/// <param name="Y1">The bottom edge (px).</param>
/// <param name="Radius">The corner radius (px), at most half the shorter side.</param>
/// <param name="Bevel">The bevel (refracting rim) width (px).</param>
/// <param name="RefractionScale">The per-kind refraction strength multiplier.</param>
/// <param name="IsAccentFilled">Whether the capsule is a solid accent fill under the rim.</param>
internal readonly record struct GlassCapsuleGeometry(
    int Id,
    float X0,
    float Y0,
    float X1,
    float Y1,
    float Radius,
    float Bevel,
    float RefractionScale,
    bool IsAccentFilled)
{
    /// <summary>Gets the width (px).</summary>
    public float Width => X1 - X0;

    /// <summary>Gets the height (px).</summary>
    public float Height => Y1 - Y0;
}

/// <summary>An integer pixel rectangle (left/top inclusive, right/bottom exclusive).</summary>
/// <param name="X0">The left edge.</param>
/// <param name="Y0">The top edge.</param>
/// <param name="X1">The right edge.</param>
/// <param name="Y1">The bottom edge.</param>
internal readonly record struct GlassRect(int X0, int Y0, int X1, int Y1)
{
    /// <summary>Gets the width.</summary>
    public int Width => X1 - X0;

    /// <summary>Gets the height.</summary>
    public int Height => Y1 - Y0;

    /// <summary>Gets whether the rectangle is empty.</summary>
    public bool IsEmpty => X1 <= X0 || Y1 <= Y0;

    /// <summary>Returns the union with <paramref name="other"/> (an empty side is ignored).</summary>
    /// <param name="other">The other rectangle.</param>
    /// <returns>The union.</returns>
    public GlassRect Union(GlassRect other)
        => IsEmpty ? other : other.IsEmpty ? this : new(Math.Min(X0, other.X0), Math.Min(Y0, other.Y0), Math.Max(X1, other.X1), Math.Max(Y1, other.Y1));
}

/// <summary>The resolved per-frame plan of the Liquid Glass pass.</summary>
internal sealed class GlassFramePlan
{
    /// <summary>Gets the visible capsules (at most <see cref="GlassLayout.MaxCapsules"/>), in scene order.</summary>
    public List<GlassCapsuleGeometry> Capsules { get; } = new(GlassLayout.MaxCapsules);

    /// <summary>Gets or sets the canvas region the pyramid covers (aligned to the deepest level).</summary>
    public GlassRect Region { get; set; }

    /// <summary>Gets or sets the number of downsample passes (levels 1..N are produced).</summary>
    public int DownLevels { get; set; }

    /// <summary>Gets or sets the integer part of the blur depth (the level the pure upsample chain starts from).</summary>
    public int BlurLevel { get; set; }

    /// <summary>Gets or sets the fractional part of the blur depth (blend toward one level deeper).</summary>
    public float BlurFraction { get; set; }

    /// <summary>Gets or sets the level the per-capsule luminance is tapped from.</summary>
    public int LuminanceLevel { get; set; }

    /// <summary>Gets or sets whether the scroll-edge band is drawn.</summary>
    public bool DrawBand { get; set; }

    /// <summary>Gets or sets the band rectangle drawn into the canvas (toolbar band plus the fade below it).</summary>
    public GlassRect BandRect { get; set; }

    /// <summary>Gets or sets the toolbar band height (px).</summary>
    public float BandHeightPixels { get; set; }

    /// <summary>Gets or sets the fade height below the band (px).</summary>
    public float BandFadePixels { get; set; }

    /// <summary>Gets or sets the scroll-edge factor in [0, 1].</summary>
    public float ScrollFactor { get; set; }

    /// <summary>Gets or sets the physical pixels per DIP.</summary>
    public float PixelsPerDip { get; set; }

    /// <summary>Gets or sets the outer padding of a capsule quad (shadow and anti-aliasing), in pixels.</summary>
    public float CapsulePadding { get; set; }
}

/// <summary>
/// Pure planning of a Liquid Glass frame (M2-DESIGN §2): capsule DIP → pixel geometry, the intensity → look mapping, the blur
/// depth and the pyramid region restricted to the toolbar band and the capsule neighbourhoods.
/// </summary>
internal static class GlassLayout
{
    /// <summary>The most capsules drawn per frame (the size of the constant-buffer arrays in <c>Glass.hlsl</c>).</summary>
    public const int MaxCapsules = 64;

    /// <summary>The deepest pyramid level (levels 0..5: level 0 is the region copy).</summary>
    public const int MaxLevel = 5;

    /// <summary>The level the per-capsule average luminance is read from.</summary>
    public const int PreferredLuminanceLevel = 3;

    /// <summary>The fade below the toolbar band over which the scroll-edge band ends, in DIPs.</summary>
    public const double BandFadeDips = GlassScene.ToolbarBandFadeDips;

    /// <summary>The capsule drop-shadow opacity in the light theme (VISUAL-SPEC capsule shadow <c>#1F000000</c>).</summary>
    public const float LightShadowOpacity = 0.12f;

    /// <summary>The capsule drop-shadow opacity in the dark theme (VISUAL-SPEC capsule shadow <c>#59000000</c>).</summary>
    public const float DarkShadowOpacity = 0.35f;

    /// <summary>Scroll-edge factors at or below this are treated as zero (no band, no cost).</summary>
    public const double MinScrollFactor = 1e-3;

    /// <summary>
    /// The continuous blur depth (in pyramid levels) for an intensity: the frosted end (0) blurs to level 4 at 1 px/DIP
    /// (about 12 DIP), one level deeper per doubling of the pixel density (capped at 5); the ultraclear end (1) is 2.7 levels
    /// shallower (a light ~1–2 DIP blur). Always ≥ 1.
    /// </summary>
    /// <param name="intensity">The intensity in [0, 1].</param>
    /// <param name="pixelsPerDip">The physical pixels per DIP.</param>
    /// <returns>The blur depth in [1, 5].</returns>
    public static double BlurDepth(double intensity, double pixelsPerDip)
    {
        var frosted = Math.Clamp(4.0 + Math.Log2(Math.Max(pixelsPerDip, 0.25)), 2.0, MaxLevel);
        return Math.Clamp(frosted - (2.7 * Math.Clamp(intensity, 0.0, 1.0)), 1.0, MaxLevel);
    }

    /// <summary>The share of the sharp (level 0) sample in the glass body: 0 up to intensity 0.75, rising to 0.6 at 1.</summary>
    /// <param name="intensity">The intensity in [0, 1].</param>
    /// <returns>The clarity in [0, 0.6].</returns>
    public static float Clarity(float intensity) => 0.6f * SmoothStep(0.75f, 1f, intensity);

    /// <summary>The adaptive tint mix: 0.30 (frosted) to 0.06 (ultraclear).</summary>
    /// <param name="intensity">The intensity in [0, 1].</param>
    /// <returns>The tint amount.</returns>
    public static float TintAmount(float intensity) => Lerp(0.30f, 0.06f, intensity);

    /// <summary>The glass thickness as a multiple of the bevel width: 0.55 (frosted) to 1.0 (ultraclear, strong refraction).</summary>
    /// <param name="intensity">The intensity in [0, 1].</param>
    /// <returns>The refraction depth factor.</returns>
    public static float RefractionDepth(float intensity) => Lerp(0.55f, 1.0f, intensity);

    /// <summary>The per-channel IOR spread of the chromatic dispersion: 0.02 (frosted) to 0.05 (ultraclear).</summary>
    /// <param name="intensity">The intensity in [0, 1].</param>
    /// <returns>The IOR spread.</returns>
    public static float Dispersion(float intensity) => Lerp(0.02f, 0.05f, intensity);

    /// <summary>Converts a capsule from DIPs to canvas pixels and applies the per-kind bevel tuning.</summary>
    /// <param name="capsule">The capsule.</param>
    /// <param name="scaleX">The horizontal DIP → pixel scale.</param>
    /// <param name="scaleY">The vertical DIP → pixel scale.</param>
    /// <returns>The pixel geometry.</returns>
    public static GlassCapsuleGeometry ToPixels(GlassCapsule capsule, float scaleX, float scaleY)
    {
        ArgumentNullException.ThrowIfNull(capsule);
        var b = capsule.BoundsDips;
        var x0 = (float)(b.X * scaleX);
        var y0 = (float)(b.Y * scaleY);
        var x1 = (float)((b.X + b.Width) * scaleX);
        var y1 = (float)((b.Y + b.Height) * scaleY);
        var minSide = Math.Min(x1 - x0, y1 - y0);
        var pxPerDip = Math.Min(scaleX, scaleY);
        var radius = Math.Clamp((float)(capsule.EffectiveCornerRadius * pxPerDip), 0f, 0.5f * minSide);
        var (bevelShare, bevelCapDips, refraction) = capsule.Kind switch
        {
            GlassCapsuleKind.Loupe => (0.35f, 40f, 1.2f),
            GlassCapsuleKind.Popover => (0.25f, 10f, 0.7f),
            _ => (0.25f, 16f, 1.0f),
        };
        var bevel = Math.Max(1f, Math.Min(bevelShare * minSide, bevelCapDips * pxPerDip));
        return new GlassCapsuleGeometry(capsule.Id, x0, y0, x1, y1, radius, bevel, refraction, capsule.IsAccentFilled);
    }

    /// <summary>Plans one frame; returns <see langword="false"/> when there is nothing to draw (the pass then costs nothing).</summary>
    /// <param name="scene">The glass scene.</param>
    /// <param name="width">The canvas width (px).</param>
    /// <param name="height">The canvas height (px).</param>
    /// <param name="scaleX">The horizontal DIP → pixel scale.</param>
    /// <param name="scaleY">The vertical DIP → pixel scale.</param>
    /// <param name="bandHeightPixels">The toolbar band height (px).</param>
    /// <param name="plan">The plan to fill.</param>
    /// <returns>Whether the frame has glass to draw.</returns>
    public static bool TryPlan(GlassScene scene, int width, int height, float scaleX, float scaleY, double bandHeightPixels, GlassFramePlan plan)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(plan);
        plan.Capsules.Clear();
        if (!scene.Enabled || width <= 0 || height <= 0)
        {
            return false;
        }

        var pxPerDip = 0.5f * (scaleX + scaleY);
        plan.PixelsPerDip = pxPerDip;
        plan.CapsulePadding = MathF.Ceiling(5f * pxPerDip) + 1f;
        foreach (var capsule in scene.Capsules)
        {
            if (plan.Capsules.Count == MaxCapsules)
            {
                break;
            }

            var geometry = ToPixels(capsule, scaleX, scaleY);
            if (geometry.Width < 1f || geometry.Height < 1f
                || geometry.X1 + plan.CapsulePadding <= 0f || geometry.Y1 + plan.CapsulePadding <= 0f
                || geometry.X0 - plan.CapsulePadding >= width || geometry.Y0 - plan.CapsulePadding >= height)
            {
                continue;
            }

            plan.Capsules.Add(geometry);
        }

        var factor = scene.ScrollEdgeFactor;
        var band = Math.Clamp(bandHeightPixels, 0.0, height);
        plan.DrawBand = factor > MinScrollFactor && band > 0.0;
        plan.ScrollFactor = plan.DrawBand ? (float)factor : 0f;
        plan.BandHeightPixels = (float)band;
        plan.BandFadePixels = (float)(BandFadeDips * scaleY);
        plan.BandRect = plan.DrawBand
            ? new GlassRect(0, 0, width, (int)Math.Min(height, Math.Ceiling(band + plan.BandFadePixels)))
            : default;
        if (plan.Capsules.Count == 0 && !plan.DrawBand)
        {
            return false;
        }

        // Blur depth: integer start level of the pure upsample chain plus a blend toward one level deeper.
        var depth = BlurDepth(scene.Intensity, pxPerDip);
        var level = Math.Min((int)Math.Floor(depth), MaxLevel);
        var fraction = level >= MaxLevel ? 0f : (float)(depth - level);
        if (fraction < 1e-3f)
        {
            fraction = 0f;
        }

        plan.BlurLevel = level;
        plan.BlurFraction = fraction;
        var down = level + (fraction > 0f ? 1 : 0);
        plan.LuminanceLevel = PreferredLuminanceLevel;
        if (plan.Capsules.Count > 0)
        {
            down = Math.Max(down, PreferredLuminanceLevel);
        }

        plan.DownLevels = Math.Clamp(down, 1, MaxLevel);

        // Pyramid region: the capsule neighbourhoods and the band, inflated by the blur reach, aligned to the deepest level.
        var unit = 1 << plan.DownLevels;
        var margin = (2 * unit) + (int)plan.CapsulePadding;
        var region = default(GlassRect);
        foreach (var c in plan.Capsules)
        {
            region = region.Union(new GlassRect(
                (int)MathF.Floor(c.X0) - margin,
                (int)MathF.Floor(c.Y0) - margin,
                (int)MathF.Ceiling(c.X1) + margin,
                (int)MathF.Ceiling(c.Y1) + margin));
        }

        if (plan.DrawBand)
        {
            region = region.Union(new GlassRect(0, 0, width, plan.BandRect.Y1 + margin));
        }

        var x0 = Math.Max(0, region.X0) / unit * unit;
        var y0 = Math.Max(0, region.Y0) / unit * unit;
        var x1 = Math.Min(width, AlignUp(Math.Min(width, region.X1), unit));
        var y1 = Math.Min(height, AlignUp(Math.Min(height, region.Y1), unit));
        plan.Region = new GlassRect(x0, y0, Math.Max(x1, x0 + 1), Math.Max(y1, y0 + 1));
        return true;
    }

    /// <summary>The valid texel count of a level for a region extent (at least 1).</summary>
    /// <param name="extent">The level-0 extent.</param>
    /// <param name="level">The level.</param>
    /// <returns>The level extent.</returns>
    public static int LevelExtent(int extent, int level) => Math.Max(1, (extent + (1 << level) - 1) >> level);

    private static int AlignUp(int value, int unit) => (value + unit - 1) / unit * unit;

    private static float Lerp(float a, float b, float t) => a + ((b - a) * Math.Clamp(t, 0f, 1f));

    private static float SmoothStep(float edge0, float edge1, float x)
    {
        var t = Math.Clamp((x - edge0) / (edge1 - edge0), 0f, 1f);
        return t * t * (3f - (2f * t));
    }
}
