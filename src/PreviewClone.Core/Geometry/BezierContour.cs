namespace PreviewClone.Core.Geometry;

/// <summary>
/// A closed contour made of contiguous cubic Bézier segments (segment <c>i</c> ends where segment <c>i + 1</c> starts and
/// the last ends where the first starts). Contours are filled with the <b>non-zero winding</b> rule; holes are wound
/// opposite to the contour that encloses them (Milestone 3: signature outlines, vector stamp appearances).
/// </summary>
public sealed class BezierContour
{
    /// <summary>The tolerance used to validate contiguity and closure (relative to the contour size, at least 1e-6).</summary>
    public const double ContinuityTolerance = 1e-6;

    /// <summary>Initializes a new contour.</summary>
    /// <param name="segments">At least one segment, contiguous and closed.</param>
    /// <exception cref="ArgumentException">The segments are empty, not finite, not contiguous or not closed.</exception>
    public BezierContour(IReadOnlyList<CubicBezier> segments)
    {
        ArgumentNullException.ThrowIfNull(segments);
        if (segments.Count == 0)
        {
            throw new ArgumentException("A contour needs at least one segment.", nameof(segments));
        }

        var copy = segments.ToArray();
        var bounds = copy[0].ControlBounds;
        foreach (var s in copy)
        {
            if (!s.IsFinite)
            {
                throw new ArgumentException("Contour points must be finite.", nameof(segments));
            }

            bounds = bounds.Union(s.ControlBounds);
        }

        var tolerance = Math.Max(ContinuityTolerance, Math.Max(bounds.Width, bounds.Height) * ContinuityTolerance);
        for (var i = 0; i < copy.Length; i++)
        {
            var next = copy[(i + 1) % copy.Length];
            if (!copy[i].P3.IsNear(next.P0, tolerance))
            {
                throw new ArgumentException(
                    i == copy.Length - 1 ? "The contour is not closed." : $"Segment {i} does not end where segment {i + 1} starts.",
                    nameof(segments));
            }
        }

        Segments = copy;
        ControlBounds = bounds;
    }

    /// <summary>Gets the segments.</summary>
    public IReadOnlyList<CubicBezier> Segments { get; }

    /// <summary>Gets the bounding box of all control points (contains the contour).</summary>
    public RectD ControlBounds { get; }

    /// <summary>Creates a contour from a closed polygon (straight segments; the closing edge is implied).</summary>
    /// <param name="points">At least three vertices.</param>
    /// <returns>The contour.</returns>
    /// <exception cref="ArgumentException">Fewer than three points.</exception>
    public static BezierContour FromPolygon(IReadOnlyList<PointD> points)
    {
        ArgumentNullException.ThrowIfNull(points);
        if (points.Count < 3)
        {
            throw new ArgumentException("A polygon contour needs at least three points.", nameof(points));
        }

        var segments = new CubicBezier[points.Count];
        for (var i = 0; i < points.Count; i++)
        {
            segments[i] = CubicBezier.Line(points[i], points[(i + 1) % points.Count]);
        }

        return new BezierContour(segments);
    }

    /// <summary>Returns a polygon approximation (first point not repeated at the end).</summary>
    /// <param name="tolerance">The maximum deviation (&gt; 0).</param>
    /// <returns>The vertices.</returns>
    public IReadOnlyList<PointD> Flatten(double tolerance)
    {
        var points = new List<PointD> { Segments[0].P0 };
        foreach (var s in Segments)
        {
            s.Flatten(points, tolerance);
        }

        points.RemoveAt(points.Count - 1); // the closing point equals the first
        return points;
    }

    /// <summary>
    /// Returns the signed area of the flattened contour (shoelace; positive when the contour runs counter-clockwise in a
    /// y-up space, i.e. clockwise on screen in a y-down space).
    /// </summary>
    /// <param name="tolerance">The flattening tolerance.</param>
    /// <returns>The signed area.</returns>
    public double SignedArea(double tolerance = 1e-3)
    {
        var p = Flatten(tolerance);
        var area = 0.0;
        for (var i = 0; i < p.Count; i++)
        {
            var a = p[i];
            var b = p[(i + 1) % p.Count];
            area += (a.X * b.Y) - (b.X * a.Y);
        }

        return area / 2;
    }

    /// <summary>Returns the contour with every point transformed.</summary>
    /// <param name="matrix">The transform.</param>
    /// <returns>The transformed contour.</returns>
    public BezierContour Transform(Matrix2D matrix) => new(Segments.Select(s => s.Transform(matrix)).ToArray());

    /// <summary>Returns the contour traversed in the opposite direction.</summary>
    /// <returns>The reversed contour.</returns>
    public BezierContour Reverse() => new(Segments.Reverse().Select(s => s.Reverse()).ToArray());
}
