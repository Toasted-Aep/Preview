using System.Globalization;

namespace PreviewClone.Core.Geometry;

/// <summary>
/// A quadrilateral given by its four corners in reading order of the content it encloses (Milestone 3: OCR word and
/// line boxes, which may be rotated). Corners are in whatever coordinate space the owner documents (source pixels,
/// image pixels or PDF page points).
/// </summary>
/// <param name="TopLeft">The corner at the start of the text's top edge.</param>
/// <param name="TopRight">The corner at the end of the text's top edge.</param>
/// <param name="BottomRight">The corner at the end of the text's bottom edge.</param>
/// <param name="BottomLeft">The corner at the start of the text's bottom edge.</param>
public readonly record struct QuadD(PointD TopLeft, PointD TopRight, PointD BottomRight, PointD BottomLeft)
{
    /// <summary>Gets the axis-aligned bounding box.</summary>
    public RectD Bounds => RectD.BoundingBox([TopLeft, TopRight, BottomRight, BottomLeft]);

    /// <summary>Gets the centroid of the four corners.</summary>
    public PointD Center => new(
        (TopLeft.X + TopRight.X + BottomRight.X + BottomLeft.X) / 4,
        (TopLeft.Y + TopRight.Y + BottomRight.Y + BottomLeft.Y) / 4);

    /// <summary>Gets the length of the top edge.</summary>
    public double Width => TopLeft.DistanceTo(TopRight);

    /// <summary>Gets the distance between the midpoints of the top and bottom edges.</summary>
    public double Height => Midpoint(TopLeft, TopRight).DistanceTo(Midpoint(BottomLeft, BottomRight));

    /// <summary>Gets the angle of the top edge in degrees (atan2 of the TopLeft→TopRight direction; 0 = horizontal).</summary>
    public double AngleDegrees => Math.Atan2(TopRight.Y - TopLeft.Y, TopRight.X - TopLeft.X) * (180 / Math.PI);

    /// <summary>Gets a value indicating whether every corner is finite.</summary>
    public bool IsFinite => TopLeft.IsFinite && TopRight.IsFinite && BottomRight.IsFinite && BottomLeft.IsFinite;

    /// <summary>Returns the corners as a four-element array (TopLeft, TopRight, BottomRight, BottomLeft).</summary>
    /// <returns>The corners.</returns>
    public PointD[] ToArray() => [TopLeft, TopRight, BottomRight, BottomLeft];

    /// <summary>Creates the quad of an axis-aligned rectangle (y-down: Top is the smaller y).</summary>
    /// <param name="rect">The rectangle.</param>
    /// <returns>The quad.</returns>
    public static QuadD FromRect(RectD rect)
    {
        var r = rect.Normalize();
        return new QuadD(r.TopLeft, r.TopRight, r.BottomRight, r.BottomLeft);
    }

    /// <summary>Creates a quad from four points in TopLeft, TopRight, BottomRight, BottomLeft order.</summary>
    /// <param name="corners">Exactly four points.</param>
    /// <returns>The quad.</returns>
    /// <exception cref="ArgumentException">The list does not hold exactly four points.</exception>
    public static QuadD FromPoints(IReadOnlyList<PointD> corners)
    {
        ArgumentNullException.ThrowIfNull(corners);
        return corners.Count == 4
            ? new QuadD(corners[0], corners[1], corners[2], corners[3])
            : throw new ArgumentException("A quad needs exactly four points.", nameof(corners));
    }

    /// <summary>Transforms every corner (the corner roles are kept).</summary>
    /// <param name="matrix">The transform.</param>
    /// <returns>The transformed quad.</returns>
    public QuadD Transform(Matrix2D matrix)
        => new(matrix.Transform(TopLeft), matrix.Transform(TopRight), matrix.Transform(BottomRight), matrix.Transform(BottomLeft));

    /// <summary>
    /// Returns whether <paramref name="point"/> lies inside the quad (or on its edge), for convex quads of either winding.
    /// </summary>
    /// <param name="point">The point.</param>
    /// <param name="tolerance">Extra distance outside the edges that still counts as inside.</param>
    /// <returns><see langword="true"/> when inside.</returns>
    public bool Contains(PointD point, double tolerance = 0)
    {
        ReadOnlySpan<PointD> c = [TopLeft, TopRight, BottomRight, BottomLeft];
        var area = 0.0;
        for (var i = 0; i < 4; i++)
        {
            var a = c[i];
            var b = c[(i + 1) % 4];
            area += (a.X * b.Y) - (b.X * a.Y);
        }

        var sign = area >= 0 ? 1.0 : -1.0;
        for (var i = 0; i < 4; i++)
        {
            var a = c[i];
            var b = c[(i + 1) % 4];
            var edge = b - a;
            var length = edge.Length;
            if (length <= 0)
            {
                continue;
            }

            // Signed distance of the point to the edge line, positive towards the interior.
            var cross = ((edge.X * (point.Y - a.Y)) - (edge.Y * (point.X - a.X))) * sign / length;
            if (cross < -tolerance)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Returns the shortest distance from <paramref name="point"/> to the quad (0 inside).</summary>
    /// <param name="point">The point.</param>
    /// <returns>The distance.</returns>
    public double DistanceTo(PointD point)
    {
        if (Contains(point))
        {
            return 0;
        }

        ReadOnlySpan<PointD> c = [TopLeft, TopRight, BottomRight, BottomLeft];
        var best = double.PositiveInfinity;
        for (var i = 0; i < 4; i++)
        {
            best = Math.Min(best, SegmentDistance(point, c[i], c[(i + 1) % 4]));
        }

        return best;
    }

    /// <summary>
    /// Returns the sub-quad between fractions <paramref name="start"/> and <paramref name="end"/> of the top/bottom edges
    /// (used to select part of a word or to split a line quad into word quads).
    /// </summary>
    /// <param name="start">The start fraction in [0, 1].</param>
    /// <param name="end">The end fraction in [0, 1].</param>
    /// <returns>The sub-quad.</returns>
    public QuadD Slice(double start, double end)
    {
        start = Math.Clamp(start, 0, 1);
        end = Math.Clamp(end, start, 1);
        return new QuadD(
            Lerp(TopLeft, TopRight, start),
            Lerp(TopLeft, TopRight, end),
            Lerp(BottomLeft, BottomRight, end),
            Lerp(BottomLeft, BottomRight, start));
    }

    /// <inheritdoc />
    public override string ToString()
        => string.Create(CultureInfo.InvariantCulture, $"[{TopLeft} {TopRight} {BottomRight} {BottomLeft}]");

    private static PointD Midpoint(PointD a, PointD b) => new((a.X + b.X) / 2, (a.Y + b.Y) / 2);

    private static PointD Lerp(PointD a, PointD b, double t) => new(a.X + ((b.X - a.X) * t), a.Y + ((b.Y - a.Y) * t));

    private static double SegmentDistance(PointD p, PointD a, PointD b)
    {
        var ab = b - a;
        var lengthSquared = (ab.X * ab.X) + (ab.Y * ab.Y);
        var t = lengthSquared <= 0 ? 0 : Math.Clamp((((p.X - a.X) * ab.X) + ((p.Y - a.Y) * ab.Y)) / lengthSquared, 0, 1);
        return p.DistanceTo(new PointD(a.X + (ab.X * t), a.Y + (ab.Y * t)));
    }
}
