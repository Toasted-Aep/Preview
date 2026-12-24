using PreviewClone.Core.Geometry;

namespace PreviewClone.Overlay.Geometry;

/// <summary>A flattened figure of an <see cref="OverlayPath"/>: a polyline, closed or open.</summary>
/// <param name="Points">The polyline points.</param>
/// <param name="IsClosed">Whether the figure was closed.</param>
public sealed record FlattenedFigure(IReadOnlyList<PointD> Points, bool IsClosed);

/// <summary>
/// An immutable, renderer-neutral vector path (one or more figures). The Win2D presenter replays the segments into a
/// <c>CanvasPathBuilder</c>; the rasterise-on-save path and hit testing flatten it.
/// </summary>
public sealed class OverlayPath
{
    private const double SimilarityTolerance = 1e-9;

    /// <summary>Initializes a path.</summary>
    /// <param name="segments">The commands; every figure must start with <see cref="PathSegmentKind.MoveTo"/>.</param>
    /// <param name="fillRule">The fill rule.</param>
    /// <exception cref="ArgumentException">A drawing command precedes the first move-to.</exception>
    public OverlayPath(IEnumerable<PathSegment> segments, PathFillRule fillRule = PathFillRule.NonZero)
    {
        ArgumentNullException.ThrowIfNull(segments);
        var list = segments.ToArray();
        if (list.Length > 0 && list[0].Kind != PathSegmentKind.MoveTo)
        {
            throw new ArgumentException("A path must start with a MoveTo segment.", nameof(segments));
        }

        Segments = list;
        FillRule = fillRule;
    }

    /// <summary>Gets an empty path.</summary>
    public static OverlayPath Empty { get; } = new([]);

    /// <summary>Gets the commands.</summary>
    public IReadOnlyList<PathSegment> Segments { get; }

    /// <summary>Gets the fill rule.</summary>
    public PathFillRule FillRule { get; }

    /// <summary>Gets a value indicating whether the path has no segments.</summary>
    public bool IsEmpty => Segments.Count == 0;

    /// <summary>Gets the number of figures (move-to commands).</summary>
    public int FigureCount => Segments.Count(s => s.Kind == PathSegmentKind.MoveTo);

    /// <summary>Returns the bounds of the flattened path (curves included exactly up to the flattening tolerance).</summary>
    /// <returns>The bounds, or <see cref="RectD.Empty"/> for an empty path.</returns>
    public RectD GetBounds() => RectD.BoundingBox(Flatten(0.05).SelectMany(f => f.Points));

    /// <summary>
    /// Returns the path mapped through <paramref name="transform"/>. Arcs stay arcs under similarity transforms
    /// (uniform scale, rotation, reflection, translation); otherwise they are converted to cubic Beziers first, so the
    /// result is always exact.
    /// </summary>
    /// <param name="transform">The transform.</param>
    /// <returns>The transformed path.</returns>
    public OverlayPath Transform(Matrix2D transform)
    {
        if (transform.IsIdentity)
        {
            return this;
        }

        var isSimilarity = IsSimilarity(transform, out var scale, out var xAxisAngle, out var reflects);
        var result = new List<PathSegment>(Segments.Count);
        var current = PointD.Zero;
        var figureStart = PointD.Zero;
        foreach (var segment in Segments)
        {
            switch (segment.Kind)
            {
                case PathSegmentKind.MoveTo:
                    result.Add(PathSegment.MoveTo(transform.Transform(segment.Point)));
                    current = figureStart = segment.Point;
                    break;
                case PathSegmentKind.LineTo:
                    result.Add(PathSegment.LineTo(transform.Transform(segment.Point)));
                    current = segment.Point;
                    break;
                case PathSegmentKind.QuadTo:
                    result.Add(PathSegment.QuadTo(transform.Transform(segment.Control1), transform.Transform(segment.Point)));
                    current = segment.Point;
                    break;
                case PathSegmentKind.CubicTo:
                    result.Add(PathSegment.CubicTo(transform.Transform(segment.Control1), transform.Transform(segment.Control2), transform.Transform(segment.Point)));
                    current = segment.Point;
                    break;
                case PathSegmentKind.ArcTo:
                    if (isSimilarity)
                    {
                        var rotation = reflects ? xAxisAngle - segment.RotationDegrees : xAxisAngle + segment.RotationDegrees;
                        result.Add(PathSegment.ArcTo(
                            transform.Transform(segment.Point),
                            segment.RadiusX * scale,
                            segment.RadiusY * scale,
                            rotation,
                            segment.IsLargeArc,
                            reflects ? !segment.SweepPositive : segment.SweepPositive));
                    }
                    else
                    {
                        foreach (var cubic in ArcToCubics(current, segment))
                        {
                            result.Add(PathSegment.CubicTo(transform.Transform(cubic.Control1), transform.Transform(cubic.Control2), transform.Transform(cubic.Point)));
                        }
                    }

                    current = segment.Point;
                    break;
                case PathSegmentKind.Close:
                    result.Add(segment);
                    current = figureStart;
                    break;
            }
        }

        return new OverlayPath(result, FillRule);
    }

    /// <summary>Returns the path with every arc replaced by cubic Beziers.</summary>
    /// <returns>The arc-free path.</returns>
    public OverlayPath WithArcsAsCubics()
    {
        if (Segments.All(s => s.Kind != PathSegmentKind.ArcTo))
        {
            return this;
        }

        var result = new List<PathSegment>(Segments.Count + 8);
        var current = PointD.Zero;
        var figureStart = PointD.Zero;
        foreach (var segment in Segments)
        {
            if (segment.Kind == PathSegmentKind.ArcTo)
            {
                result.AddRange(ArcToCubics(current, segment));
            }
            else
            {
                result.Add(segment);
            }

            (current, figureStart) = Advance(segment, current, figureStart);
        }

        return new OverlayPath(result, FillRule);
    }

    /// <summary>Flattens the path into polylines.</summary>
    /// <param name="tolerance">The maximum chord error in path units (positive).</param>
    /// <returns>One polyline per figure.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="tolerance"/> is not positive.</exception>
    public IReadOnlyList<FlattenedFigure> Flatten(double tolerance)
    {
        if (!(tolerance > 0))
        {
            throw new ArgumentOutOfRangeException(nameof(tolerance), tolerance, "The tolerance must be positive.");
        }

        var figures = new List<FlattenedFigure>();
        List<PointD>? points = null;
        var current = PointD.Zero;
        var figureStart = PointD.Zero;
        void FinishFigure(bool closed)
        {
            if (points is { Count: > 0 })
            {
                figures.Add(new FlattenedFigure(points.ToArray(), closed));
            }

            points = null;
        }

        foreach (var segment in WithArcsAsCubics().Segments)
        {
            switch (segment.Kind)
            {
                case PathSegmentKind.MoveTo:
                    FinishFigure(false);
                    points = [segment.Point];
                    break;
                case PathSegmentKind.LineTo:
                    (points ??= [current]).Add(segment.Point);
                    break;
                case PathSegmentKind.QuadTo:
                    points ??= [current];
                    AddQuad(points, current, segment.Control1, segment.Point, tolerance);
                    break;
                case PathSegmentKind.CubicTo:
                    points ??= [current];
                    AddCubic(points, current, segment.Control1, segment.Control2, segment.Point, tolerance);
                    break;
                case PathSegmentKind.Close:
                    FinishFigure(true);
                    break;
            }

            (current, figureStart) = Advance(segment, current, figureStart);
        }

        FinishFigure(false);
        return figures;
    }

    /// <summary>Converts one SVG arc segment starting at <paramref name="from"/> into cubic Bezier segments.</summary>
    /// <param name="from">The current point.</param>
    /// <param name="arc">The arc segment.</param>
    /// <returns>The cubic segments (a straight line when a radius is zero).</returns>
    public static IReadOnlyList<PathSegment> ArcToCubics(PointD from, PathSegment arc)
    {
        var to = arc.Point;
        var rx = Math.Abs(arc.RadiusX);
        var ry = Math.Abs(arc.RadiusY);
        if (from.IsNear(to, 1e-12))
        {
            return [];
        }

        if (rx < 1e-12 || ry < 1e-12)
        {
            return [PathSegment.LineTo(to)];
        }

        // SVG 1.1 implementation notes F.6.5: endpoint to centre parameterisation.
        var phi = arc.RotationDegrees * Math.PI / 180;
        var cosPhi = Math.Cos(phi);
        var sinPhi = Math.Sin(phi);
        var dx2 = (from.X - to.X) / 2;
        var dy2 = (from.Y - to.Y) / 2;
        var x1p = (cosPhi * dx2) + (sinPhi * dy2);
        var y1p = (-sinPhi * dx2) + (cosPhi * dy2);
        var lambda = ((x1p * x1p) / (rx * rx)) + ((y1p * y1p) / (ry * ry));
        if (lambda > 1)
        {
            var s = Math.Sqrt(lambda);
            rx *= s;
            ry *= s;
        }

        var numerator = (rx * rx * ry * ry) - (rx * rx * y1p * y1p) - (ry * ry * x1p * x1p);
        var denominator = (rx * rx * y1p * y1p) + (ry * ry * x1p * x1p);
        var coefficient = denominator > 0 ? Math.Sqrt(Math.Max(0, numerator / denominator)) : 0;
        if (arc.IsLargeArc == arc.SweepPositive)
        {
            coefficient = -coefficient;
        }

        var cxp = coefficient * (rx * y1p / ry);
        var cyp = coefficient * -(ry * x1p / rx);
        var cx = (cosPhi * cxp) - (sinPhi * cyp) + ((from.X + to.X) / 2);
        var cy = (sinPhi * cxp) + (cosPhi * cyp) + ((from.Y + to.Y) / 2);
        var theta1 = Math.Atan2((y1p - cyp) / ry, (x1p - cxp) / rx);
        var theta2 = Math.Atan2((-y1p - cyp) / ry, (-x1p - cxp) / rx);
        var delta = theta2 - theta1;
        if (arc.SweepPositive && delta < 0)
        {
            delta += 2 * Math.PI;
        }
        else if (!arc.SweepPositive && delta > 0)
        {
            delta -= 2 * Math.PI;
        }

        var count = Math.Max(1, (int)Math.Ceiling(Math.Abs(delta) / (Math.PI / 2) - 1e-9));
        var step = delta / count;
        var k = 4.0 / 3.0 * Math.Tan(step / 4);
        PointD Map(double ux, double uy) => new(cx + (rx * cosPhi * ux) - (ry * sinPhi * uy), cy + (rx * sinPhi * ux) + (ry * cosPhi * uy));

        var result = new PathSegment[count];
        var a = theta1;
        for (var i = 0; i < count; i++)
        {
            var b = a + step;
            var (sa, ca) = Math.SinCos(a);
            var (sb, cb) = Math.SinCos(b);
            var c1 = Map(ca - (k * sa), sa + (k * ca));
            var c2 = Map(cb + (k * sb), sb - (k * cb));
            var end = i == count - 1 ? to : Map(cb, sb);
            result[i] = PathSegment.CubicTo(c1, c2, end);
            a = b;
        }

        return result;
    }

    private static (PointD Current, PointD FigureStart) Advance(PathSegment segment, PointD current, PointD figureStart) => segment.Kind switch
    {
        PathSegmentKind.MoveTo => (segment.Point, segment.Point),
        PathSegmentKind.Close => (figureStart, figureStart),
        _ => (segment.Point, figureStart),
    };

    private static bool IsSimilarity(Matrix2D m, out double scale, out double xAxisAngleDegrees, out bool reflects)
    {
        var xLength2 = (m.M11 * m.M11) + (m.M12 * m.M12);
        var yLength2 = (m.M21 * m.M21) + (m.M22 * m.M22);
        var dot = (m.M11 * m.M21) + (m.M12 * m.M22);
        var reference = Math.Max(xLength2, yLength2);
        scale = Math.Sqrt(xLength2);
        xAxisAngleDegrees = Math.Atan2(m.M12, m.M11) * 180 / Math.PI;
        reflects = m.Determinant < 0;
        return reference > 0
               && Math.Abs(xLength2 - yLength2) <= SimilarityTolerance * reference
               && Math.Abs(dot) <= SimilarityTolerance * reference;
    }

    private static void AddQuad(List<PointD> points, PointD p0, PointD p1, PointD p2, double tolerance)
    {
        var length = p0.DistanceTo(p1) + p1.DistanceTo(p2);
        var n = Math.Clamp((int)Math.Ceiling(Math.Sqrt(length / tolerance)), 1, 256);
        for (var i = 1; i <= n; i++)
        {
            var t = (double)i / n;
            var u = 1 - t;
            points.Add(new PointD(
                (u * u * p0.X) + (2 * u * t * p1.X) + (t * t * p2.X),
                (u * u * p0.Y) + (2 * u * t * p1.Y) + (t * t * p2.Y)));
        }
    }

    private static void AddCubic(List<PointD> points, PointD p0, PointD p1, PointD p2, PointD p3, double tolerance)
    {
        var length = p0.DistanceTo(p1) + p1.DistanceTo(p2) + p2.DistanceTo(p3);
        var n = Math.Clamp((int)Math.Ceiling(Math.Sqrt(length / tolerance)), 1, 512);
        for (var i = 1; i <= n; i++)
        {
            var t = (double)i / n;
            var u = 1 - t;
            var a = u * u * u;
            var b = 3 * u * u * t;
            var c = 3 * u * t * t;
            var d = t * t * t;
            points.Add(new PointD(
                (a * p0.X) + (b * p1.X) + (c * p2.X) + (d * p3.X),
                (a * p0.Y) + (b * p1.Y) + (c * p2.Y) + (d * p3.Y)));
        }
    }
}
