using PreviewClone.Core.Geometry;
using PreviewClone.Core.Signatures;

namespace PreviewClone.Vault.Capture;

/// <summary>
/// Potrace-style vectorisation of one traced boundary (after P. Selinger, "Potrace: a polygon-based tracing algorithm", 2003):
/// <list type="number">
/// <item>straight sub-paths (no four directions, every vertex within a tolerance of the chord, found with an angular cone in
/// O(1) per step);</item>
/// <item>the polygon with the fewest edges (greedy cover from every start within the first edge's reach);</item>
/// <item>vertex adjustment: each vertex moves to the point within its unit square that minimises the squared distance to the
/// least-squares lines of its two edges' path points (sub-pixel accuracy from the staircase);</item>
/// <item>Potrace smoothing (α from the vertex's distance to its neighbours' chord; α ≥ 1 keeps a corner, otherwise a cubic
/// through the edge midpoints);</item>
/// <item>curve optimisation: the smoothed outline is sampled densely and refitted with the error-bounded Schneider fitter
/// (<see cref="BezierFitter.FitClosed"/>), so every segment stays within the requested tolerance of the outline.</item>
/// </list>
/// </summary>
internal static class PotraceFitter
{
    private const double StraightTolerance = 0.9;
    private const double AlphaMax = 1.0;
    private const int MaxSpan = 400;

    /// <summary>Vectorises a traced contour.</summary>
    /// <param name="contour">The lattice contour.</param>
    /// <param name="tolerance">The maximum Bézier fitting error in pixels.</param>
    /// <returns>The closed Bézier contour (same orientation as the input).</returns>
    public static BezierContour Fit(TracedContour contour, double tolerance)
    {
        var pts = contour.Points.Select(p => new PointD(p.X, p.Y)).ToArray();
        var n = pts.Length;
        if (n <= 8)
        {
            return BezierContour.FromPolygon(RemoveCollinear(pts));
        }

        var reach = ComputeReach(pts);
        var polygon = OptimalPolygon(reach, n);
        if (polygon.Count < 3)
        {
            polygon = [0, n / 3, 2 * n / 3];
        }

        var vertices = AdjustVertices(pts, polygon);
        var samples = SampleSmoothed(vertices);
        try
        {
            return BezierFitter.FitClosed(samples, tolerance, cornerAngleDegrees: 40);
        }
        catch (ArgumentException)
        {
            return BezierContour.FromPolygon(vertices);
        }
    }

    /// <summary>For every path index, the number of steps the straight sub-path starting there can extend (≥ 1).</summary>
    /// <param name="pts">The path.</param>
    /// <returns>The reach lengths.</returns>
    internal static int[] ComputeReach(PointD[] pts)
    {
        var n = pts.Length;
        var reach = new int[n];
        for (var i = 0; i < n; i++)
        {
            var dirs = 0;
            double lo = double.NegativeInfinity, hi = double.PositiveInfinity, reference = double.NaN;
            var best = 1;
            for (var step = 1; step < Math.Min(n, MaxSpan); step++)
            {
                var prev = pts[(i + step - 1) % n];
                var cur = pts[(i + step) % n];
                dirs |= DirectionBit(cur - prev);
                if (dirs == 0b1111)
                {
                    break;
                }

                var v = cur - pts[i];
                var r = v.Length;
                var theta = Math.Atan2(v.Y, v.X);
                if (double.IsNaN(reference))
                {
                    reference = theta;
                }

                var rel = Math.IEEERemainder(theta - reference, 2 * Math.PI);
                if (rel < lo || rel > hi)
                {
                    break;
                }

                best = step;
                if (r > StraightTolerance)
                {
                    var half = Math.Asin(StraightTolerance / r);
                    lo = Math.Max(lo, rel - half);
                    hi = Math.Min(hi, rel + half);
                }
            }

            reach[i] = best;
        }

        return reach;
    }

    private static int DirectionBit(PointD d) => d.X > 0 ? 1 : d.X < 0 ? 2 : d.Y > 0 ? 4 : 8;

    private static List<int> OptimalPolygon(int[] reach, int n)
    {
        List<int>? best = null;
        for (var s = 0; s <= Math.Min(reach[0], n - 1); s++)
        {
            var verts = new List<int> { s };
            var cur = s;
            while (true)
            {
                var next = cur + reach[cur % n];
                if (next >= s + n)
                {
                    break;
                }

                verts.Add(next);
                cur = next;
                if (best is not null && verts.Count >= best.Count)
                {
                    break;
                }
            }

            if (best is null || verts.Count < best.Count)
            {
                best = verts;
            }
        }

        return best!;
    }

    private static PointD[] AdjustVertices(PointD[] pts, List<int> polygon)
    {
        var n = pts.Length;
        var m = polygon.Count;
        var lines = new (double Nx, double Ny, double Offset)[m];
        for (var k = 0; k < m; k++)
        {
            var from = polygon[k];
            var to = k + 1 < m ? polygon[k + 1] : polygon[0] + n;
            double sx = 0, sy = 0;
            var count = to - from + 1;
            for (var t = from; t <= to; t++)
            {
                sx += pts[t % n].X;
                sy += pts[t % n].Y;
            }

            var cx = sx / count;
            var cy = sy / count;
            double sxx = 0, syy = 0, sxy = 0;
            for (var t = from; t <= to; t++)
            {
                var p = pts[t % n];
                sxx += (p.X - cx) * (p.X - cx);
                syy += (p.Y - cy) * (p.Y - cy);
                sxy += (p.X - cx) * (p.Y - cy);
            }

            var angle = 0.5 * Math.Atan2(2 * sxy, sxx - syy);
            var (nx, ny) = (-Math.Sin(angle), Math.Cos(angle));
            lines[k] = (nx, ny, (nx * cx) + (ny * cy));
        }

        var result = new PointD[m];
        for (var k = 0; k < m; k++)
        {
            var original = pts[polygon[k] % n];
            var l1 = lines[(k + m - 1) % m];
            var l2 = lines[k];
            result[k] = MinimizeInSquare(original, l1, l2);
        }

        return result;
    }

    private static PointD MinimizeInSquare(PointD center, (double Nx, double Ny, double Offset) l1, (double Nx, double Ny, double Offset) l2)
    {
        // Q(x, y) = a x² + 2 b x y + c y² + 2 d x + 2 e y + f, the summed squared distances to both lines.
        double a = 0, b = 0, c = 0, d = 0, e = 0, f = 0;
        foreach (var (nx, ny, o) in new[] { l1, l2 })
        {
            a += nx * nx;
            b += nx * ny;
            c += ny * ny;
            d -= o * nx;
            e -= o * ny;
            f += o * o;
        }

        double Q(double x, double y) => (a * x * x) + (2 * b * x * y) + (c * y * y) + (2 * d * x) + (2 * e * y) + f;
        var det = (a * c) - (b * b);
        if (det > 1e-6)
        {
            var x = ((-d * c) + (e * b)) / det;
            var y = ((-e * a) + (d * b)) / det;
            if (Math.Abs(x - center.X) <= 0.5 && Math.Abs(y - center.Y) <= 0.5)
            {
                return new PointD(x, y);
            }
        }

        var best = center;
        var bestQ = Q(center.X, center.Y);
        foreach (var sx in new[] { -0.5, 0.5 })
        {
            var x = center.X + sx;
            var y = c > 1e-12 ? Math.Clamp(-((b * x) + e) / c, center.Y - 0.5, center.Y + 0.5) : center.Y;
            if (Q(x, y) < bestQ)
            {
                (best, bestQ) = (new PointD(x, y), Q(x, y));
            }
        }

        foreach (var sy in new[] { -0.5, 0.5 })
        {
            var y = center.Y + sy;
            var x = a > 1e-12 ? Math.Clamp(-((b * y) + d) / a, center.X - 0.5, center.X + 0.5) : center.X;
            if (Q(x, y) < bestQ)
            {
                (best, bestQ) = (new PointD(x, y), Q(x, y));
            }
        }

        return best;
    }

    private static List<PointD> SampleSmoothed(PointD[] v)
    {
        var m = v.Length;
        var samples = new List<PointD>();
        for (var j = 0; j < m; j++)
        {
            var vi = v[(j + m - 1) % m];
            var vj = v[j];
            var vk = v[(j + 1) % m];
            var start = (vi + vj) * 0.5;
            var end = (vj + vk) * 0.5;
            var denom = DDenom(vi, vk);
            double alpha;
            if (denom != 0)
            {
                var dd = Math.Abs(DPara(vi, vj, vk) / denom);
                alpha = (dd > 1 ? 1 - (1 / dd) : 0) / 0.75;
            }
            else
            {
                alpha = 4 / 3.0;
            }

            if (alpha >= AlphaMax)
            {
                AddLine(samples, start, vj);
                AddLine(samples, vj, end);
            }
            else
            {
                alpha = Math.Clamp(alpha, 0.55, 1);
                var p1 = vi + ((vj - vi) * (0.5 + (0.5 * alpha)));
                var p2 = vk + ((vj - vk) * (0.5 + (0.5 * alpha)));
                var curve = new CubicBezier(start, p1, p2, end);
                var length = start.DistanceTo(p1) + p1.DistanceTo(p2) + p2.DistanceTo(end);
                var count = Math.Max(2, (int)Math.Ceiling(length / 0.4));
                for (var s = 0; s < count; s++)
                {
                    Append(samples, curve.Evaluate(s / (double)count));
                }
            }
        }

        if (samples.Count > 1 && samples[^1].IsNear(samples[0], 1e-9))
        {
            samples.RemoveAt(samples.Count - 1);
        }

        return samples;
    }

    private static void AddLine(List<PointD> samples, PointD a, PointD b)
    {
        var count = Math.Max(1, (int)Math.Ceiling(a.DistanceTo(b) / 0.5));
        for (var s = 0; s < count; s++)
        {
            Append(samples, a + ((b - a) * (s / (double)count)));
        }
    }

    private static void Append(List<PointD> samples, PointD p)
    {
        if (samples.Count == 0 || !samples[^1].IsNear(p, 1e-9))
        {
            samples.Add(p);
        }
    }

    private static double DPara(PointD p0, PointD p1, PointD p2) => ((p1.X - p0.X) * (p2.Y - p0.Y)) - ((p2.X - p0.X) * (p1.Y - p0.Y));

    private static double DDenom(PointD p0, PointD p2)
    {
        var ry = Math.Sign(p2.X - p0.X);
        var rx = -Math.Sign(p2.Y - p0.Y);
        return (ry * (p2.X - p0.X)) - (rx * (p2.Y - p0.Y));
    }

    private static PointD[] RemoveCollinear(PointD[] pts)
    {
        var result = new List<PointD>();
        for (var i = 0; i < pts.Length; i++)
        {
            var prev = pts[(i + pts.Length - 1) % pts.Length];
            var next = pts[(i + 1) % pts.Length];
            var cross = ((pts[i].X - prev.X) * (next.Y - prev.Y)) - ((pts[i].Y - prev.Y) * (next.X - prev.X));
            if (Math.Abs(cross) > 1e-9)
            {
                result.Add(pts[i]);
            }
        }

        return result.Count >= 3 ? [.. result] : pts;
    }
}
