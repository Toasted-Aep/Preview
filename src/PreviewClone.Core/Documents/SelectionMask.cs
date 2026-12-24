using PreviewClone.Core.Geometry;

namespace PreviewClone.Core.Documents;

/// <summary>The tool that produced an image selection.</summary>
public enum SelectionKind
{
    /// <summary>Rectangular selection.</summary>
    Rectangle,

    /// <summary>Elliptical selection.</summary>
    Ellipse,

    /// <summary>Freehand lasso.</summary>
    Lasso,

    /// <summary>Edge-snapping Smart Lasso.</summary>
    SmartLasso,

    /// <summary>Instant Alpha colour-tolerance wand.</summary>
    InstantAlpha,

    /// <summary>Subject / foreground extraction (Milestone 3).</summary>
    Subject,
}

/// <summary>An image selection in image pixel coordinates (top-left origin, y-down).</summary>
/// <param name="Kind">The tool that produced it.</param>
/// <param name="Bounds">The bounding box in pixels.</param>
public abstract record SelectionMask(SelectionKind Kind, RectD Bounds)
{
    /// <summary>Returns <see langword="true"/> when the point (pixel coordinates) is inside the selection.</summary>
    /// <param name="point">The point in image pixels.</param>
    /// <returns>Whether the point is selected.</returns>
    public abstract bool Contains(PointD point);

    /// <summary>Returns <see langword="true"/> when the centre of pixel (<paramref name="x"/>, <paramref name="y"/>) is selected.</summary>
    /// <param name="x">The pixel column.</param>
    /// <param name="y">The pixel row.</param>
    /// <returns>Whether the pixel is selected.</returns>
    public bool ContainsPixel(int x, int y) => Contains(new PointD(x + 0.5, y + 0.5));
}

/// <summary>A rectangular selection.</summary>
/// <param name="Bounds">The selected rectangle in pixels.</param>
public sealed record RectSelection(RectD Bounds) : SelectionMask(SelectionKind.Rectangle, Bounds.Normalize())
{
    /// <inheritdoc />
    public override bool Contains(PointD point) => Bounds.Contains(point);
}

/// <summary>An elliptical selection inscribed in <see cref="SelectionMask.Bounds"/>.</summary>
/// <param name="Bounds">The ellipse's bounding rectangle in pixels.</param>
public sealed record EllipseSelection(RectD Bounds) : SelectionMask(SelectionKind.Ellipse, Bounds.Normalize())
{
    /// <inheritdoc />
    public override bool Contains(PointD point)
    {
        var b = Bounds;
        if (b.IsEmpty)
        {
            return false;
        }

        var rx = b.Width / 2;
        var ry = b.Height / 2;
        var dx = (point.X - b.Center.X) / rx;
        var dy = (point.Y - b.Center.Y) / ry;
        return (dx * dx) + (dy * dy) <= 1.0;
    }
}

/// <summary>A polygonal selection (lasso, smart lasso); the outline is closed implicitly; even-odd fill.</summary>
/// <param name="Points">The outline vertices in pixels.</param>
/// <param name="Tool">The tool that produced the outline (<see cref="SelectionKind.Lasso"/> by default).</param>
public sealed record PathSelection(IReadOnlyList<PointD> Points, SelectionKind Tool = SelectionKind.Lasso)
    : SelectionMask(Tool, RectD.BoundingBox(Points ?? throw new ArgumentNullException(nameof(Points))))
{
    /// <inheritdoc />
    public override bool Contains(PointD point)
    {
        var pts = Points;
        if (pts.Count < 3)
        {
            return false;
        }

        var inside = false;
        for (int i = 0, j = pts.Count - 1; i < pts.Count; j = i++)
        {
            var pi = pts[i];
            var pj = pts[j];
            if ((pi.Y > point.Y) != (pj.Y > point.Y)
                && point.X < ((pj.X - pi.X) * (point.Y - pi.Y) / (pj.Y - pi.Y)) + pi.X)
            {
                inside = !inside;
            }
        }

        return inside;
    }
}

/// <summary>
/// A per-pixel selection covering the image (<c>Width × Height</c> coverage bytes, 0 = unselected, 255 = fully
/// selected; a pixel counts as selected for hit-testing at coverage ≥ 128).
/// </summary>
/// <param name="Width">The mask width in pixels.</param>
/// <param name="Height">The mask height in pixels.</param>
/// <param name="Alpha">The coverage bytes, row-major, <c>Width × Height</c> long.</param>
/// <param name="Tool">The tool that produced the mask (<see cref="SelectionKind.InstantAlpha"/> by default).</param>
public sealed record BitmapSelection(int Width, int Height, byte[] Alpha, SelectionKind Tool = SelectionKind.InstantAlpha)
    : SelectionMask(Tool, new RectD(0, 0, Width, Height))
{
    /// <summary>Gets the coverage bytes (validated to hold exactly <c>Width × Height</c> entries).</summary>
    public byte[] Alpha { get; init; } = Alpha is not null && Width > 0 && Height > 0 && Alpha.LongLength == (long)Width * Height
        ? Alpha
        : throw new ArgumentException("The alpha mask must contain exactly Width × Height bytes and both dimensions must be positive.", nameof(Alpha));

    /// <summary>Returns the coverage of pixel (<paramref name="x"/>, <paramref name="y"/>), or 0 outside the mask.</summary>
    /// <param name="x">The pixel column.</param>
    /// <param name="y">The pixel row.</param>
    /// <returns>The coverage (0..255).</returns>
    public byte CoverageAt(int x, int y)
        => x >= 0 && y >= 0 && x < Width && y < Height ? Alpha[(y * Width) + x] : (byte)0;

    /// <inheritdoc />
    public override bool Contains(PointD point)
        => CoverageAt((int)Math.Floor(point.X), (int)Math.Floor(point.Y)) >= 128;
}
