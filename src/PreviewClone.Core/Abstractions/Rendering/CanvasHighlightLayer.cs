using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Core.Abstractions.Rendering;

/// <summary>
/// A highlight fill composited into everything drawn beneath it with the <b>screen</b> blend, evaluated in display-referred
/// space (M2-DESIGN §3, dark-aware highlights on a page in PDF Dark Appearance). Per covered pixel and sRGB-encoded channel:
/// <c>result = 1 − (1 − page)·(1 − colour·alpha·coverage)</c>, where <c>page</c> is the content already composited at that
/// pixel, clamped to SDR white (1.0) before encoding, and <c>coverage</c> is the anti-aliased union coverage of
/// <see cref="Quads"/> (<see cref="CanvasHighlightMath"/> is the CPU reference renderers must match).
/// </summary>
/// <remarks>
/// <para>The layer is drawn at its position in <see cref="CanvasScene.Layers"/>: everything before it is the "page". Light text
/// under the highlight stays light and the dark paper is lifted into a muted tinted band, so highlighted text stays legible.
/// Several highlight layers compose as successive screens (the operation is commutative, so their order does not matter).</para>
/// <para>In scRGB output the canvas is SDR-white-referred (1.0 = SDR white), so the blend applies to the SDR range only: a page
/// value above 1.0 keeps its excess over SDR white unchanged and the blend never raises a pixel above <c>max(1, page)</c>.</para>
/// <para>Renderers that cannot composite it (<see cref="ICanvasRenderer.SupportsHighlightLayers"/> is <see langword="false"/>)
/// ignore the layer; the host then draws the highlight itself.</para>
/// </remarks>
/// <param name="Quads">
/// The convex quadrilaterals in view DIPs that form the fill. Their union is filled: overlapping or abutting quads of one layer
/// count once (no darker seams or double-screened overlaps). Degenerate (zero-area) quads are ignored.
/// </param>
/// <param name="Color">The sRGB fill colour; its alpha multiplies <see cref="CanvasLayer.Opacity"/>.</param>
public sealed record CanvasHighlightLayer(IReadOnlyList<QuadD> Quads, ColorRgba Color) : CanvasLayer
{
    /// <summary>Gets the overlay item the fill belongs to (diagnostics and tests), or <see langword="null"/>.</summary>
    public Guid? ItemId { get; init; }

    /// <summary>
    /// Gets the effective source alpha in [0, 1]: <see cref="CanvasLayer.Opacity"/> × <see cref="ColorRgba.A"/> / 255
    /// (non-finite opacities count as 0).
    /// </summary>
    public double EffectiveAlpha
    {
        get
        {
            var opacity = float.IsFinite(Opacity) ? Math.Clamp(Opacity, 0f, 1f) : 0f;
            return opacity * (Color.A / 255.0);
        }
    }

    /// <summary>Gets the bounding box of <see cref="Quads"/> in view DIPs (empty when there are none).</summary>
    /// <returns>The bounds.</returns>
    public RectD GetBounds()
    {
        if (Quads is not { Count: > 0 })
        {
            return RectD.Empty;
        }

        var bounds = Quads[0].Bounds;
        for (var i = 1; i < Quads.Count; i++)
        {
            bounds = bounds.Union(Quads[i].Bounds);
        }

        return bounds;
    }
}
