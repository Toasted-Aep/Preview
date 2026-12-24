using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Core.Color;

/// <summary>
/// Decides whether a filled vector path is a chromatic fill that keeps its colours under Dark Appearance (M2-DESIGN §3
/// bucket 3, <see cref="ImageContentClass.ChromaticFill"/>). Deterministic and pure.
/// </summary>
/// <remarks>
/// <para>A fill qualifies when its sRGB fill colour has OKLCH chroma ≥
/// <see cref="DarkAppearanceParameters.ChromaticFillMinChroma"/>, its alpha is ≥ <see cref="MinAlpha"/>, and its covered
/// page-space area (fill rule applied, clipped) is between <see cref="DarkAppearanceParameters.ChromaticFillMinAreaFraction"/>
/// and <see cref="DarkAppearanceParameters.ChromaticFillMaxAreaFraction"/> of the page area (inclusive), so neutral greys,
/// tiny bullets and rules, and page-sized backgrounds keep inverting with the page.</para>
/// <para>Shadings and pattern fills are not preserved (documented gap): their resolved fill colour is not the painted colour.</para>
/// </remarks>
public static class ChromaticFillClassifier
{
    /// <summary>The minimum fill alpha (constant opacity) of a qualifying fill, in [0, 1].</summary>
    public const double MinAlpha = 0.5;

    /// <summary>Returns the OKLCH chroma of a colour's RGB channels (alpha is ignored).</summary>
    /// <param name="color">The straight-alpha sRGB colour.</param>
    /// <returns>The chroma (≈ 0 for neutral colours, up to ≈ 0.32 for saturated sRGB primaries).</returns>
    public static double Chroma(ColorRgba color) => ColorSpaces.ToOkLch(ColorSpaces.SrgbToOkLab(color)).C;

    /// <summary>Returns whether a fill colour is chromatic and opaque enough to qualify.</summary>
    /// <param name="fill">The straight-alpha sRGB fill colour (alpha = constant fill opacity).</param>
    /// <param name="parameters">The parameters, or <see langword="null"/> for <see cref="DarkAppearanceParameters.Default"/>.</param>
    /// <returns>Whether the colour qualifies.</returns>
    public static bool IsChromatic(ColorRgba fill, DarkAppearanceParameters? parameters = null)
    {
        var p = parameters ?? DarkAppearanceParameters.Default;
        return fill.A / 255.0 >= MinAlpha && Chroma(fill) >= p.ChromaticFillMinChroma;
    }

    /// <summary>Returns whether a fill area lies within the qualifying share of the page area.</summary>
    /// <param name="fillArea">The covered area of the fill in square points.</param>
    /// <param name="pageArea">The page area in square points.</param>
    /// <param name="parameters">The parameters, or <see langword="null"/> for <see cref="DarkAppearanceParameters.Default"/>.</param>
    /// <returns>Whether the area qualifies (always <see langword="false"/> for a non-positive or non-finite page area).</returns>
    public static bool IsAreaInRange(double fillArea, double pageArea, DarkAppearanceParameters? parameters = null)
    {
        if (!(pageArea > 0) || !double.IsFinite(pageArea) || !double.IsFinite(fillArea) || fillArea <= 0)
        {
            return false;
        }

        var p = parameters ?? DarkAppearanceParameters.Default;
        var fraction = fillArea / pageArea;
        return fraction >= p.ChromaticFillMinAreaFraction && fraction <= p.ChromaticFillMaxAreaFraction;
    }

    /// <summary>Returns whether a fill qualifies as a <see cref="ImageContentClass.ChromaticFill"/>.</summary>
    /// <param name="fill">The straight-alpha sRGB fill colour.</param>
    /// <param name="fillArea">The covered area of the fill in square points.</param>
    /// <param name="pageArea">The page area in square points.</param>
    /// <param name="parameters">The parameters, or <see langword="null"/> for <see cref="DarkAppearanceParameters.Default"/>.</param>
    /// <returns>Whether the fill qualifies.</returns>
    public static bool Qualifies(ColorRgba fill, double fillArea, double pageArea, DarkAppearanceParameters? parameters = null)
        => IsChromatic(fill, parameters) && IsAreaInRange(fillArea, pageArea, parameters);

    /// <summary>
    /// Returns the area covered by an outline under a fill rule, optionally clipped to a rectangle. Exact for polygons whose
    /// edges do not cross; where edges cross (self-intersecting paths) the error is a small fraction of the crossing slabs.
    /// </summary>
    /// <param name="outline">The closed rings (implicitly closed; rings with fewer than three points cover nothing).</param>
    /// <param name="fillRule">The fill rule.</param>
    /// <param name="clip">The clip rectangle, or <see langword="null"/>.</param>
    /// <returns>The covered area in square units of the outline coordinates.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="outline"/> is <see langword="null"/>.</exception>
    public static double FillArea(IReadOnlyList<IReadOnlyList<PointD>> outline, PdfFillRule fillRule, RectD? clip = null)
    {
        ArgumentNullException.ThrowIfNull(outline);
        IEnumerable<IReadOnlyList<PointD>> rings = outline.Where(r => r is not null);
        if (clip is { } c)
        {
            rings = rings.Select(r => (IReadOnlyList<PointD>)PolygonFill.ClipRing(r, c));
        }

        return PolygonFill.Area(rings, fillRule);
    }
}
