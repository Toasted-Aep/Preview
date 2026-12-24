using PreviewClone.Core.Geometry;

namespace PreviewClone.Pdf.Redaction;

/// <summary>One path segment in page space (a cubic Bézier carries its two control points).</summary>
/// <param name="Kind">The segment kind.</param>
/// <param name="Point">The end point.</param>
/// <param name="Control1">The first control point (Bézier only).</param>
/// <param name="Control2">The second control point (Bézier only).</param>
/// <param name="Close">Whether the subpath is closed after this segment.</param>
internal readonly record struct PathSegment(PathSegmentKind Kind, PointD Point, PointD Control1, PointD Control2, bool Close);

/// <summary>The kind of a <see cref="PathSegment"/>.</summary>
internal enum PathSegmentKind
{
    /// <summary>Starts a subpath.</summary>
    MoveTo,

    /// <summary>A straight line.</summary>
    LineTo,

    /// <summary>A cubic Bézier curve.</summary>
    BezierTo,
}

/// <summary>A flattened subpath (polyline) in page space.</summary>
/// <param name="Points">The vertices.</param>
/// <param name="Closed">Whether the subpath is closed.</param>
internal sealed record Polyline(List<PointD> Points, bool Closed);

/// <summary>
/// Pure geometry behind path redaction: Bézier flattening, cutting filled regions and stroked centre lines around
/// redaction rectangles, and pixel-footprint tests for image zeroing. All coordinates are PDF page space.
/// </summary>
internal static class RedactionGeometry
{
    /// <summary>The maximum deviation of a flattened curve from the true curve, in points.</summary>
    public const double FlatteningTolerance = 0.05;

    /// <summary>Returns whether two rectangles overlap with positive area.</summary>
    /// <param name="a">The first rectangle.</param>
    /// <param name="b">The second rectangle.</param>
    /// <returns>Whether they overlap.</returns>
    public static bool Overlaps(RectD a, RectD b)
    {
        var x = Math.Min(a.Right, b.Right) - Math.Max(a.Left, b.Left);
        var y = Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Top, b.Top);
        return x > 1e-9 && y > 1e-9;
    }

    /// <summary>Returns whether <paramref name="inner"/> lies inside <paramref name="outer"/> (with a small tolerance).</summary>
    /// <param name="outer">The outer rectangle.</param>
    /// <param name="inner">The inner rectangle.</param>
    /// <returns>Whether it is contained.</returns>
    public static bool ContainsRect(RectD outer, RectD inner)
        => inner.Left >= outer.Left - 1e-6 && inner.Right <= outer.Right + 1e-6 && inner.Top >= outer.Top - 1e-6 && inner.Bottom <= outer.Bottom + 1e-6;

    /// <summary>Flattens path segments into polylines (one per subpath) within <see cref="FlatteningTolerance"/>.</summary>
    /// <param name="segments">The segments in page space.</param>
    /// <returns>The polylines.</returns>
    public static List<Polyline> Flatten(IReadOnlyList<PathSegment> segments) => Flatten(segments, FlatteningTolerance);

    /// <summary>Flattens path segments into polylines (one per subpath).</summary>
    /// <param name="segments">The segments in page space.</param>
    /// <param name="tolerance">The maximum deviation of a flattened curve from the true curve, in points (positive).</param>
    /// <returns>The polylines.</returns>
    public static List<Polyline> Flatten(IReadOnlyList<PathSegment> segments, double tolerance)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(tolerance);
        var result = new List<Polyline>();
        List<PointD>? current = null;
        var start = default(PointD);
        foreach (var segment in segments)
        {
            switch (segment.Kind)
            {
                case PathSegmentKind.MoveTo:
                    Finish(false);
                    current = [segment.Point];
                    start = segment.Point;
                    break;
                case PathSegmentKind.LineTo:
                    current ??= [start];
                    current.Add(segment.Point);
                    break;
                case PathSegmentKind.BezierTo:
                    current ??= [start];
                    AddBezier(current, current[^1], segment.Control1, segment.Control2, segment.Point, tolerance);
                    break;
            }

            if (segment.Close && current is not null)
            {
                Finish(true);
                current = null;
            }
        }

        Finish(false);
        return result;

        void Finish(bool closed)
        {
            if (current is { Count: > 0 })
            {
                result.Add(new Polyline(current, closed));
            }

            current = null;
        }
    }

    /// <summary>
    /// Removes the parts of a filled region that fall inside any of the holes. Each subpath is cut into the up-to-four
    /// bands around a hole (Sutherland–Hodgman against each convex band), which preserves the winding number of every
    /// point outside the hole, so both the non-zero and even-odd fill rules render exactly as before outside the holes.
    /// </summary>
    /// <param name="subpaths">The flattened subpaths (treated as closed).</param>
    /// <param name="holes">The redaction rectangles.</param>
    /// <returns>The remaining polygons.</returns>
    public static List<List<PointD>> SubtractFromFill(IEnumerable<Polyline> subpaths, IReadOnlyList<RectD> holes)
    {
        var polygons = subpaths.Where(s => s.Points.Count >= 3).Select(s => s.Points).ToList();
        foreach (var hole in holes)
        {
            var next = new List<List<PointD>>();
            foreach (var polygon in polygons)
            {
                var bounds = RectD.BoundingBox(polygon);
                if (!Overlaps(bounds, hole))
                {
                    next.Add(polygon);
                    continue;
                }

                foreach (var band in Bands(hole))
                {
                    var clipped = ClipPolygon(polygon, band);
                    if (clipped.Count >= 3 && Math.Abs(SignedArea(clipped)) > 1e-9)
                    {
                        next.Add(clipped);
                    }
                }
            }

            polygons = next;
        }

        return polygons;
    }

    /// <summary>Removes the parts of stroked centre lines that fall inside any (already widened) hole.</summary>
    /// <param name="subpaths">The flattened subpaths.</param>
    /// <param name="holes">The holes, already inflated by the stroke's reach.</param>
    /// <returns>The remaining polylines (closed only when a closed subpath survived untouched).</returns>
    public static List<Polyline> SubtractFromStroke(IEnumerable<Polyline> subpaths, IReadOnlyList<RectD> holes)
    {
        var result = new List<Polyline>();
        foreach (var subpath in subpaths)
        {
            var points = subpath.Points;
            if (points.Count == 0)
            {
                continue;
            }

            var vertices = new List<PointD>(points);
            if (subpath.Closed && !vertices[0].IsNear(vertices[^1], 1e-9))
            {
                vertices.Add(vertices[0]);
            }

            if (vertices.Count == 1)
            {
                // A lone point (zero-length subpath: round caps draw a dot).
                if (!holes.Any(h => h.Contains(vertices[0])))
                {
                    result.Add(subpath);
                }

                continue;
            }

            var pieces = new List<List<PointD>>();
            var untouched = true;
            for (var i = 0; i + 1 < vertices.Count; i++)
            {
                foreach (var (a, b) in SubtractSegment(vertices[i], vertices[i + 1], holes))
                {
                    if (!a.IsNear(vertices[i], 1e-9) || !b.IsNear(vertices[i + 1], 1e-9))
                    {
                        untouched = false;
                    }

                    if (pieces.Count > 0 && pieces[^1][^1].IsNear(a, 1e-9))
                    {
                        pieces[^1].Add(b);
                    }
                    else
                    {
                        pieces.Add([a, b]);
                    }
                }
            }

            var kept = pieces.Sum(p => p.Count - 1);
            if (untouched && kept == vertices.Count - 1)
            {
                result.Add(subpath);
                continue;
            }

            // A closed subpath cut in the middle: its last piece continues into its first one through the start vertex.
            if (subpath.Closed && pieces.Count > 1 && pieces[0][0].IsNear(vertices[0], 1e-9) && pieces[^1][^1].IsNear(vertices[^1], 1e-9))
            {
                var last = pieces[^1];
                last.AddRange(pieces[0].Skip(1));
                pieces[0] = last;
                pieces.RemoveAt(pieces.Count - 1);
            }

            result.AddRange(pieces.Select(p => new Polyline(p, false)));
        }

        return result;
    }

    /// <summary>Clips a polygon to an axis-aligned rectangle (Sutherland–Hodgman).</summary>
    /// <param name="polygon">The polygon.</param>
    /// <param name="clip">The clip rectangle (may extend to ±∞).</param>
    /// <returns>The clipped polygon (may be empty).</returns>
    public static List<PointD> ClipPolygon(IReadOnlyList<PointD> polygon, RectD clip)
    {
        var output = new List<PointD>(polygon);
        output = ClipEdge(output, p => p.X >= clip.Left, (a, b) => IntersectX(a, b, clip.Left));
        output = ClipEdge(output, p => p.X <= clip.Right, (a, b) => IntersectX(a, b, clip.Right));
        output = ClipEdge(output, p => p.Y >= clip.Top, (a, b) => IntersectY(a, b, clip.Top));
        output = ClipEdge(output, p => p.Y <= clip.Bottom, (a, b) => IntersectY(a, b, clip.Bottom));
        return output;
    }

    /// <summary>Returns the parts of a segment outside every hole.</summary>
    /// <param name="a">The start.</param>
    /// <param name="b">The end.</param>
    /// <param name="holes">The holes.</param>
    /// <returns>The surviving sub-segments in order.</returns>
    public static List<(PointD A, PointD B)> SubtractSegment(PointD a, PointD b, IReadOnlyList<RectD> holes)
    {
        var intervals = new List<(double T0, double T1)> { (0, 1) };
        foreach (var hole in holes)
        {
            if (!LiangBarsky(a, b, hole, out var tin, out var tout) || tout - tin <= 1e-12)
            {
                continue;
            }

            var next = new List<(double, double)>();
            foreach (var (t0, t1) in intervals)
            {
                if (tout <= t0 || tin >= t1)
                {
                    next.Add((t0, t1));
                    continue;
                }

                if (tin > t0)
                {
                    next.Add((t0, tin));
                }

                if (tout < t1)
                {
                    next.Add((tout, t1));
                }
            }

            intervals = next;
        }

        var d = new PointD(b.X - a.X, b.Y - a.Y);
        return intervals
            .Where(i => i.T1 - i.T0 > 1e-12)
            .Select(i => (Lerp(a, d, i.T0), Lerp(a, d, i.T1)))
            .ToList();
    }

    /// <summary>
    /// Returns whether the footprint of image pixel (<paramref name="px"/>, <paramref name="py"/>) intersects a convex polygon
    /// given in the image's unit space (pixel rows run top-down: row 0 is v = 1).
    /// </summary>
    /// <param name="unitPolygon">The convex polygon in image unit space.</param>
    /// <param name="px">The pixel column.</param>
    /// <param name="py">The pixel row.</param>
    /// <param name="width">The bitmap width.</param>
    /// <param name="height">The bitmap height.</param>
    /// <returns>Whether they intersect with positive area.</returns>
    public static bool PixelIntersects(IReadOnlyList<PointD> unitPolygon, int px, int py, int width, int height)
    {
        var u0 = px / (double)width;
        var u1 = (px + 1) / (double)width;
        var v0 = 1 - ((py + 1) / (double)height);
        var v1 = 1 - (py / (double)height);
        return ConvexIntersectsBox(unitPolygon, u0, v0, u1, v1);
    }

    /// <summary>Separating-axis test between a convex polygon and an axis-aligned box (touching does not count).</summary>
    /// <param name="polygon">The convex polygon.</param>
    /// <param name="x0">The box's minimum x.</param>
    /// <param name="y0">The box's minimum y.</param>
    /// <param name="x1">The box's maximum x.</param>
    /// <param name="y1">The box's maximum y.</param>
    /// <returns>Whether they overlap.</returns>
    public static bool ConvexIntersectsBox(IReadOnlyList<PointD> polygon, double x0, double y0, double x1, double y1)
    {
        const double Epsilon = 1e-9;
        if (polygon.Max(p => p.X) <= x0 + Epsilon || polygon.Min(p => p.X) >= x1 - Epsilon
            || polygon.Max(p => p.Y) <= y0 + Epsilon || polygon.Min(p => p.Y) >= y1 - Epsilon)
        {
            return false;
        }

        Span<PointD> box = [new(x0, y0), new(x1, y0), new(x1, y1), new(x0, y1)];
        for (var i = 0; i < polygon.Count; i++)
        {
            var a = polygon[i];
            var b = polygon[(i + 1) % polygon.Count];
            var normal = new PointD(-(b.Y - a.Y), b.X - a.X);
            if (normal.X == 0 && normal.Y == 0)
            {
                continue;
            }

            double pMin = double.MaxValue, pMax = double.MinValue, bMin = double.MaxValue, bMax = double.MinValue;
            foreach (var p in polygon)
            {
                var d = (p.X * normal.X) + (p.Y * normal.Y);
                pMin = Math.Min(pMin, d);
                pMax = Math.Max(pMax, d);
            }

            foreach (var p in box)
            {
                var d = (p.X * normal.X) + (p.Y * normal.Y);
                bMin = Math.Min(bMin, d);
                bMax = Math.Max(bMax, d);
            }

            var scale = Math.Sqrt((normal.X * normal.X) + (normal.Y * normal.Y));
            if (pMax <= bMin + (Epsilon * scale) || bMax <= pMin + (Epsilon * scale))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Returns the signed area of a polygon (positive when counter-clockwise).</summary>
    /// <param name="polygon">The polygon.</param>
    /// <returns>The signed area.</returns>
    public static double SignedArea(IReadOnlyList<PointD> polygon)
    {
        var area = 0.0;
        for (var i = 0; i < polygon.Count; i++)
        {
            var a = polygon[i];
            var b = polygon[(i + 1) % polygon.Count];
            area += (a.X * b.Y) - (b.X * a.Y);
        }

        return area / 2;
    }

    /// <summary>The four disjoint bands whose union is the plane minus the (open) hole.</summary>
    /// <param name="hole">The hole.</param>
    /// <returns>Above, below, left and right bands.</returns>
    public static RectD[] Bands(RectD hole)
    {
        const double Far = 1e7;
        return
        [
            RectD.FromLTRB(-Far, hole.Bottom, Far, Far),
            RectD.FromLTRB(-Far, -Far, Far, hole.Top),
            RectD.FromLTRB(-Far, hole.Top, hole.Left, hole.Bottom),
            RectD.FromLTRB(hole.Right, hole.Top, Far, hole.Bottom),
        ];
    }

    private static void AddBezier(List<PointD> output, PointD p0, PointD p1, PointD p2, PointD p3, double tolerance)
    {
        // Subdivision count from the control polygon's deviation (Wang's formula for cubics).
        var ddx = Math.Max(Math.Abs(p0.X - (2 * p1.X) + p2.X), Math.Abs(p1.X - (2 * p2.X) + p3.X));
        var ddy = Math.Max(Math.Abs(p0.Y - (2 * p1.Y) + p2.Y), Math.Abs(p1.Y - (2 * p2.Y) + p3.Y));
        var dd = Math.Sqrt((ddx * ddx) + (ddy * ddy));
        var n = (int)Math.Clamp(Math.Ceiling(Math.Sqrt(0.75 * dd / tolerance)), 1, 512);
        for (var i = 1; i <= n; i++)
        {
            var t = i / (double)n;
            var u = 1 - t;
            var x = (u * u * u * p0.X) + (3 * u * u * t * p1.X) + (3 * u * t * t * p2.X) + (t * t * t * p3.X);
            var y = (u * u * u * p0.Y) + (3 * u * u * t * p1.Y) + (3 * u * t * t * p2.Y) + (t * t * t * p3.Y);
            output.Add(new PointD(x, y));
        }
    }

    private static List<PointD> ClipEdge(List<PointD> input, Func<PointD, bool> inside, Func<PointD, PointD, PointD> intersect)
    {
        var output = new List<PointD>(input.Count + 4);
        if (input.Count == 0)
        {
            return output;
        }

        var previous = input[^1];
        var previousInside = inside(previous);
        foreach (var current in input)
        {
            var currentInside = inside(current);
            if (currentInside)
            {
                if (!previousInside)
                {
                    output.Add(intersect(previous, current));
                }

                output.Add(current);
            }
            else if (previousInside)
            {
                output.Add(intersect(previous, current));
            }

            previous = current;
            previousInside = currentInside;
        }

        return output;
    }

    private static PointD IntersectX(PointD a, PointD b, double x)
    {
        var t = (x - a.X) / (b.X - a.X);
        return new PointD(x, a.Y + (t * (b.Y - a.Y)));
    }

    private static PointD IntersectY(PointD a, PointD b, double y)
    {
        var t = (y - a.Y) / (b.Y - a.Y);
        return new PointD(a.X + (t * (b.X - a.X)), y);
    }

    private static bool LiangBarsky(PointD a, PointD b, RectD rect, out double tin, out double tout)
    {
        tin = 0;
        tout = 1;
        var dx = b.X - a.X;
        var dy = b.Y - a.Y;
        Span<double> p = [-dx, dx, -dy, dy];
        Span<double> q = [a.X - rect.Left, rect.Right - a.X, a.Y - rect.Top, rect.Bottom - a.Y];
        for (var i = 0; i < 4; i++)
        {
            if (Math.Abs(p[i]) < 1e-15)
            {
                if (q[i] <= 0)
                {
                    return false; // Parallel and outside (or on the boundary).
                }

                continue;
            }

            var r = q[i] / p[i];
            if (p[i] < 0)
            {
                tin = Math.Max(tin, r);
            }
            else
            {
                tout = Math.Min(tout, r);
            }
        }

        return tin < tout;
    }

    private static PointD Lerp(PointD a, PointD d, double t) => new(a.X + (d.X * t), a.Y + (d.Y * t));
}
