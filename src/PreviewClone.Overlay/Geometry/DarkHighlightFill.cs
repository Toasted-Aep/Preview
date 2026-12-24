using System.Diagnostics.CodeAnalysis;
using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Overlay.Geometry;

/// <summary>
/// The geometry of one dark-aware highlight fill (<see cref="DarkAwareHighlight"/>), extracted from its
/// <see cref="PathPrimitive"/> so the canvas renderer can composite it with a true screen blend against the page pixels
/// (Core <c>CanvasHighlightLayer</c>), which the overlay layer above the canvas cannot do.
/// </summary>
/// <remarks>
/// A primitive qualifies when it is a <see cref="OverlayBlendHint.Screen"/> fill without stroke or shadow, with the
/// <see cref="PathFillRule.NonZero"/> rule, whose every figure is a closed convex quadrilateral (text-markup highlights are one
/// rectangle per line). Anything else keeps being drawn by the overlay presenter, so no primitive is ever lost. Zero-area
/// figures are dropped (they paint nothing).
/// </remarks>
/// <param name="ItemId">The overlay item the fill belongs to, or <see langword="null"/>.</param>
/// <param name="Quads">The quads in the primitive's space (document space for <see cref="OverlayGeometryBuilder.BuildPage"/>).</param>
/// <param name="Color">The fill colour with the primitive's opacity folded into its alpha.</param>
public sealed record DarkHighlightFill(Guid? ItemId, IReadOnlyList<QuadD> Quads, ColorRgba Color)
{
    private const double FlattenTolerance = 0.01;

    /// <summary>Extracts the fill of a dark-aware highlight primitive.</summary>
    /// <param name="primitive">The primitive.</param>
    /// <param name="fill">The fill, when the primitive qualifies.</param>
    /// <returns>Whether the primitive is a canvas-composited dark-aware highlight fill.</returns>
    public static bool TryCreate(OverlayPrimitive primitive, [NotNullWhen(true)] out DarkHighlightFill? fill)
        => TryCreate(primitive, OverlayBlendHint.Screen, out fill);

    /// <summary>
    /// Extracts the fill of a highlight primitive with the given blend: <see cref="OverlayBlendHint.Screen"/> (Dark Appearance)
    /// or <see cref="OverlayBlendHint.Multiply"/> (light paper, used by <see cref="PageMarkupComposer"/> for page thumbnails).
    /// </summary>
    /// <param name="primitive">The primitive.</param>
    /// <param name="blend">The blend the primitive must have.</param>
    /// <param name="fill">The fill, when the primitive qualifies.</param>
    /// <returns>Whether the primitive is a plain highlight fill with that blend.</returns>
    public static bool TryCreate(OverlayPrimitive primitive, OverlayBlendHint blend, [NotNullWhen(true)] out DarkHighlightFill? fill)
    {
        fill = null;
        if (primitive is not PathPrimitive { Fill: { } color, Stroke: null, HasShadow: false } path
            || path.Blend != blend
            || path.Path.IsEmpty
            || path.Path.FillRule != PathFillRule.NonZero)
        {
            return false;
        }

        var quads = new List<QuadD>();
        foreach (var figure in path.Path.Flatten(FlattenTolerance))
        {
            if (!figure.IsClosed || !TryGetQuad(figure.Points, out var quad, out var degenerate))
            {
                return false;
            }

            if (!degenerate)
            {
                quads.Add(quad);
            }
        }

        var opacity = double.IsFinite(primitive.Opacity) ? Math.Clamp(primitive.Opacity, 0, 1) : 0;
        fill = new DarkHighlightFill(primitive.ItemId, quads, color.WithAlpha((byte)Math.Round(color.A * opacity)));
        return true;
    }

    /// <summary>Returns whether a primitive is drawn by the canvas renderer (see <see cref="TryCreate(OverlayPrimitive, out DarkHighlightFill?)"/>).</summary>
    /// <param name="primitive">The primitive.</param>
    /// <returns><see langword="true"/> when the primitive qualifies.</returns>
    public static bool IsCanvasComposited(OverlayPrimitive primitive) => TryCreate(primitive, out _);

    /// <summary>Returns the fill with its quads mapped by <paramref name="transform"/> (for example document → view DIPs).</summary>
    /// <param name="transform">The transform.</param>
    /// <returns>The transformed fill.</returns>
    public DarkHighlightFill Transform(Matrix2D transform)
        => this with { Quads = Quads.Select(q => q.Transform(transform)).ToArray() };

    private static bool TryGetQuad(IReadOnlyList<PointD> points, out QuadD quad, out bool degenerate)
    {
        quad = default;
        degenerate = false;
        var count = points.Count;
        if (count > 1 && points[count - 1].DistanceTo(points[0]) < 1e-9)
        {
            count--; // An explicit closing point repeats the start.
        }

        if (count != 4)
        {
            return false;
        }

        for (var i = 0; i < 4; i++)
        {
            if (!points[i].IsFinite)
            {
                return false;
            }
        }

        // Convex when every turn has the same sign (zero turns allowed); degenerate when the area vanishes.
        var positive = false;
        var negative = false;
        var area2 = 0.0;
        for (var i = 0; i < 4; i++)
        {
            var a = points[i];
            var b = points[(i + 1) & 3];
            var c = points[(i + 2) & 3];
            var turn = ((b.X - a.X) * (c.Y - b.Y)) - ((b.Y - a.Y) * (c.X - b.X));
            positive |= turn > 1e-12;
            negative |= turn < -1e-12;
            area2 += (a.X * b.Y) - (b.X * a.Y);
        }

        if (positive && negative)
        {
            return false;
        }

        quad = new QuadD(points[0], points[1], points[2], points[3]);
        degenerate = Math.Abs(area2) < 1e-12;
        return true;
    }
}
