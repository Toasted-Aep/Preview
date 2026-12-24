using PreviewClone.Core.Geometry;

namespace PreviewClone.Overlay.Geometry;

/// <summary>Conservative painted bounds of <see cref="OverlayPrimitive"/>s, used to find out what lies in a part of the canvas.</summary>
public static class OverlayPrimitiveBounds
{
    /// <summary>
    /// Returns a rectangle that contains everything the primitive paints: outline, stroke width (with mitre tips), drop shadow
    /// and anti-aliasing. It may be larger than the ink, never smaller.
    /// </summary>
    /// <param name="primitive">The primitive in the space the bounds are wanted in (screen pixels).</param>
    /// <param name="chromeScale">The multiplier the presenter applies to stroke widths and handle sizes (1 for markup).</param>
    /// <param name="shadowScale">The pixels per DIP used for the drop-shadow offset.</param>
    /// <returns>The bounds, or an empty rectangle when the primitive paints nothing.</returns>
    public static RectD Get(OverlayPrimitive primitive, double chromeScale = 1, double shadowScale = 1)
    {
        ArgumentNullException.ThrowIfNull(primitive);
        const double antiAliasing = 1;
        switch (primitive)
        {
            case PathPrimitive path:
                if (path.Path.IsEmpty)
                {
                    return RectD.Empty;
                }

                // Mitre joins reach at most a few stroke widths past the outline (Direct2D's default mitre limit is 10 half widths).
                var stroke = path.Stroke is { } s
                    ? Math.Max(0.5, s.Width * chromeScale) * (s.LineJoin == StrokeLineJoin.Miter ? 5 : 1)
                    : 0;
                var shadow = path.HasShadow ? 2.5 * shadowScale : 0;
                return path.Path.GetBounds().Inflate(stroke + shadow + antiAliasing);
            case TextPrimitive text:
                // Text that is not clipped may run out of its box by a line or a long word: allow one box in every direction.
                var layout = new RectD(0, 0, text.LayoutSize.Width, text.LayoutSize.Height);
                var box = text.ClipToBounds ? layout : new RectD(-layout.Width, -layout.Height, 3 * layout.Width, 3 * layout.Height);
                return text.LocalToSpace.TransformBounds(box).Inflate(antiAliasing);
            case MagnifierPrimitive loupe:
                return Around(loupe.Center, loupe.Radius + (4 * chromeScale) + antiAliasing);
            case HandleGlyph glyph:
                return Around(glyph.Position, (glyph.Size * chromeScale) + (2 * chromeScale) + antiAliasing);
            default:
                return RectD.Empty;
        }
    }

    private static RectD Around(PointD center, double radius) => new(center.X - radius, center.Y - radius, 2 * radius, 2 * radius);
}
