using PreviewClone.Core.Geometry;

namespace PreviewClone.Core.Signatures;

/// <summary>
/// Error-bounded cubic Bézier fitting after P. J. Schneider, "An Algorithm for Automatically Fitting Digitized Curves"
/// (Graphics Gems, 1990): chord-length parameterisation, least-squares control points along fixed end tangents, up to four
/// Newton–Raphson reparameterisations, and recursive splitting at the point of maximum error. Optional corner detection
/// keeps sharp turns sharp (one-sided tangents).
/// </summary>
public static class BezierFitter
{
    private const int MaxIterations = 4;

    /// <summary>Fits an open polyline.</summary>
    /// <param name="points">The points (duplicates are removed; fewer than two distinct points yield no segments).</param>
    /// <param name="maxError">The maximum distance between any input point and the fitted curve (&gt; 0).</param>
    /// <param name="cornerAngleDegrees">Turns sharper than this (degrees of direction change) split the fit with one-sided tangents; ≥ 180 disables.</param>
    /// <returns>Contiguous segments from the first to the last point.</returns>
    public static IReadOnlyList<CubicBezier> Fit(IReadOnlyList<PointD> points, double maxError, double cornerAngleDegrees = 180)
    {
        ArgumentNullException.ThrowIfNull(points);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxError);
        var d = Dedupe(points, closed: false);
        var output = new List<CubicBezier>();
        if (d.Count < 2)
        {
            return output;
        }

        var corners = FindCorners(d, closed: false, cornerAngleDegrees);
        var start = 0;
        foreach (var corner in corners.Append(d.Count - 1))
        {
            if (corner <= start)
            {
                continue;
            }

            FitCubic(d, start, corner, LeftTangent(d, start), RightTangent(d, corner), maxError, output);
            start = corner;
        }

        return output;
    }

    /// <summary>Fits a closed polygon (the closing edge is implied) into a <see cref="BezierContour"/>.</summary>
    /// <param name="points">At least three distinct vertices.</param>
    /// <param name="maxError">The maximum distance between any vertex and the fitted contour (&gt; 0).</param>
    /// <param name="cornerAngleDegrees">Turns sharper than this stay sharp; ≥ 180 disables (smooth seam).</param>
    /// <returns>The contour.</returns>
    /// <exception cref="ArgumentException">Fewer than three distinct points.</exception>
    public static BezierContour FitClosed(IReadOnlyList<PointD> points, double maxError, double cornerAngleDegrees = 180)
    {
        ArgumentNullException.ThrowIfNull(points);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxError);
        var d = Dedupe(points, closed: true);
        if (d.Count < 3)
        {
            throw new ArgumentException("A closed fit needs at least three distinct points.", nameof(points));
        }

        var corners = FindCorners(d, closed: true, cornerAngleDegrees);
        var output = new List<CubicBezier>();
        if (corners.Count == 0)
        {
            // Smooth seam at vertex 0: both ends share the centred tangent.
            var ring = new List<PointD>(d) { d[0] };
            var tangent = Normalize(d[1] - d[^1], d[1] - d[0]);
            FitCubic(ring, 0, ring.Count - 1, tangent, -tangent, maxError, output);
        }
        else
        {
            // Rotate so the polygon starts at a corner, then fit corner to corner.
            var first = corners[0];
            var ring = new List<PointD>(d.Count + 1);
            for (var i = 0; i <= d.Count; i++)
            {
                ring.Add(d[(first + i) % d.Count]);
            }

            var cuts = corners.Select(c => (c - first + d.Count) % d.Count).Order().Append(d.Count).ToArray();
            for (var k = 0; k < cuts.Length - 1; k++)
            {
                if (cuts[k + 1] > cuts[k])
                {
                    FitCubic(ring, cuts[k], cuts[k + 1], LeftTangent(ring, cuts[k]), RightTangent(ring, cuts[k + 1]), maxError, output);
                }
            }
        }

        // Snap the closing point exactly onto the start.
        output[^1] = output[^1] with { P3 = output[0].P0 };
        return new BezierContour(output);
    }

    /// <summary>Returns the maximum distance from any point to the segments (sampled densely); used by tests and diagnostics.</summary>
    /// <param name="points">The points.</param>
    /// <param name="segments">The segments.</param>
    /// <param name="samplesPerSegment">The sampling density.</param>
    /// <returns>The maximum distance.</returns>
    public static double MaxDistance(IReadOnlyList<PointD> points, IReadOnlyList<CubicBezier> segments, int samplesPerSegment = 200)
    {
        ArgumentNullException.ThrowIfNull(points);
        ArgumentNullException.ThrowIfNull(segments);
        var samples = new List<PointD>();
        foreach (var s in segments)
        {
            for (var i = 0; i <= samplesPerSegment; i++)
            {
                samples.Add(s.Evaluate((double)i / samplesPerSegment));
            }
        }

        var worst = 0.0;
        foreach (var p in points)
        {
            var best = double.PositiveInfinity;
            for (var i = 0; i + 1 < samples.Count; i++)
            {
                best = Math.Min(best, SegmentDistance(p, samples[i], samples[i + 1]));
            }

            worst = Math.Max(worst, best);
        }

        return worst;
    }

    private static void FitCubic(List<PointD> d, int first, int last, PointD tHat1, PointD tHat2, double error, List<CubicBezier> output)
    {
        if (last - first == 1)
        {
            var dist = d[first].DistanceTo(d[last]) / 3;
            output.Add(new CubicBezier(d[first], d[first] + (tHat1 * dist), d[last] + (tHat2 * dist), d[last]));
            return;
        }

        var u = ChordLengthParameterize(d, first, last);
        var bezier = GenerateBezier(d, first, last, u, tHat1, tHat2);
        var (maxError, split) = ComputeMaxError(d, first, last, bezier, u);
        if (maxError <= error)
        {
            output.Add(bezier);
            return;
        }

        if (maxError <= error * 4)
        {
            for (var i = 0; i < MaxIterations; i++)
            {
                var uPrime = Reparameterize(d, first, last, u, bezier);
                bezier = GenerateBezier(d, first, last, uPrime, tHat1, tHat2);
                (maxError, split) = ComputeMaxError(d, first, last, bezier, uPrime);
                if (maxError <= error)
                {
                    output.Add(bezier);
                    return;
                }

                u = uPrime;
            }
        }

        var center = Normalize(d[split - 1] - d[split + 1], d[split - 1] - d[split]);
        FitCubic(d, first, split, tHat1, center, error, output);
        FitCubic(d, split, last, -center, tHat2, error, output);
    }

    private static CubicBezier GenerateBezier(List<PointD> d, int first, int last, double[] u, PointD tHat1, PointD tHat2)
    {
        double c00 = 0, c01 = 0, c11 = 0, x0 = 0, x1 = 0;
        var p0 = d[first];
        var p3 = d[last];
        for (var i = 0; i < u.Length; i++)
        {
            var t = u[i];
            var mt = 1 - t;
            var b0 = mt * mt * mt;
            var b1 = 3 * t * mt * mt;
            var b2 = 3 * t * t * mt;
            var b3 = t * t * t;
            var a0 = tHat1 * b1;
            var a1 = tHat2 * b2;
            c00 += Dot(a0, a0);
            c01 += Dot(a0, a1);
            c11 += Dot(a1, a1);
            var tmp = d[first + i] - ((p0 * (b0 + b1)) + (p3 * (b2 + b3)));
            x0 += Dot(a0, tmp);
            x1 += Dot(a1, tmp);
        }

        var det = (c00 * c11) - (c01 * c01);
        var alphaL = Math.Abs(det) < 1e-12 ? 0 : ((x0 * c11) - (x1 * c01)) / det;
        var alphaR = Math.Abs(det) < 1e-12 ? 0 : ((c00 * x1) - (c01 * x0)) / det;
        var segLength = p0.DistanceTo(p3);
        var epsilon = 1e-6 * segLength;
        if (alphaL < epsilon || alphaR < epsilon)
        {
            alphaL = alphaR = segLength / 3;
        }

        return new CubicBezier(p0, p0 + (tHat1 * alphaL), p3 + (tHat2 * alphaR), p3);
    }

    private static double[] Reparameterize(List<PointD> d, int first, int last, double[] u, CubicBezier bezier)
    {
        var result = new double[u.Length];
        for (var i = 0; i < u.Length; i++)
        {
            result[i] = NewtonRaphson(bezier, d[first + i], u[i]);
        }

        return result;
    }

    private static double NewtonRaphson(CubicBezier q, PointD p, double u)
    {
        var diff = q.Evaluate(u) - p;
        var d1 = q.Derivative(u);
        var d2 = q.SecondDerivative(u);
        var numerator = Dot(diff, d1);
        var denominator = Dot(d1, d1) + Dot(diff, d2);
        return Math.Abs(denominator) < 1e-12 ? u : Math.Clamp(u - (numerator / denominator), 0, 1);
    }

    private static (double MaxError, int Split) ComputeMaxError(List<PointD> d, int first, int last, CubicBezier bezier, double[] u)
    {
        var split = (first + last) / 2;
        var max = 0.0;
        for (var i = first + 1; i < last; i++)
        {
            var dist = bezier.Evaluate(u[i - first]).DistanceTo(d[i]);
            if (dist > max)
            {
                max = dist;
                split = i;
            }
        }

        return (max, Math.Clamp(split, first + 1, last - 1));
    }

    private static double[] ChordLengthParameterize(List<PointD> d, int first, int last)
    {
        var u = new double[last - first + 1];
        for (var i = first + 1; i <= last; i++)
        {
            u[i - first] = u[i - first - 1] + d[i].DistanceTo(d[i - 1]);
        }

        var total = u[^1];
        for (var i = 1; i < u.Length; i++)
        {
            u[i] = total > 0 ? u[i] / total : (double)i / (u.Length - 1);
        }

        return u;
    }

    private static List<int> FindCorners(List<PointD> d, bool closed, double cornerAngleDegrees)
    {
        var corners = new List<int>();
        if (cornerAngleDegrees >= 180)
        {
            return corners;
        }

        var cosLimit = Math.Cos(cornerAngleDegrees * Math.PI / 180);
        var from = closed ? 0 : 1;
        var to = closed ? d.Count : d.Count - 1;
        for (var i = from; i < to; i++)
        {
            var prev = d[(i - 1 + d.Count) % d.Count];
            var next = d[(i + 1) % d.Count];
            var a = Normalize(d[i] - prev, new PointD(1, 0));
            var b = Normalize(next - d[i], new PointD(1, 0));
            if (Dot(a, b) < cosLimit)
            {
                corners.Add(i);
            }
        }

        return corners;
    }

    private static List<PointD> Dedupe(IReadOnlyList<PointD> points, bool closed)
    {
        var list = new List<PointD>(points.Count);
        foreach (var p in points)
        {
            if (!p.IsFinite)
            {
                throw new ArgumentException("Points must be finite.", nameof(points));
            }

            if (list.Count == 0 || list[^1].DistanceTo(p) > 1e-9)
            {
                list.Add(p);
            }
        }

        if (closed)
        {
            while (list.Count > 1 && list[^1].DistanceTo(list[0]) <= 1e-9)
            {
                list.RemoveAt(list.Count - 1);
            }
        }

        return list;
    }

    private static PointD LeftTangent(List<PointD> d, int index) => Normalize(d[index + 1] - d[index], new PointD(1, 0));

    private static PointD RightTangent(List<PointD> d, int index) => Normalize(d[index - 1] - d[index], new PointD(-1, 0));

    private static PointD Normalize(PointD v, PointD fallback)
    {
        var length = v.Length;
        if (length > 1e-12)
        {
            return v * (1 / length);
        }

        var f = fallback.Length;
        return f > 1e-12 ? fallback * (1 / f) : new PointD(1, 0);
    }

    private static double Dot(PointD a, PointD b) => (a.X * b.X) + (a.Y * b.Y);

    private static double SegmentDistance(PointD p, PointD a, PointD b)
    {
        var ab = b - a;
        var lengthSquared = Dot(ab, ab);
        var t = lengthSquared <= 0 ? 0 : Math.Clamp(Dot(p - a, ab) / lengthSquared, 0, 1);
        return p.DistanceTo(a + (ab * t));
    }
}
