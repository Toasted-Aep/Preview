using PreviewClone.Core.Abstractions.Signatures;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Core.Signatures;

/// <summary>Centripetal Catmull–Rom interpolation (α = 0.5: no cusps or self-intersections within a segment) for stroke smoothing.</summary>
public static class CatmullRom
{
    /// <summary>
    /// Returns a densified polyline passing through every input point, with <paramref name="samplesPerSegment"/> samples per
    /// input segment (the end points are duplicated virtually). Consecutive duplicate points are dropped first.
    /// </summary>
    /// <param name="points">The control points.</param>
    /// <param name="samplesPerSegment">Samples per segment (≥ 1).</param>
    /// <param name="alpha">The knot exponent (0 uniform, 0.5 centripetal, 1 chordal).</param>
    /// <returns>The interpolated points (first and last input points included).</returns>
    public static IReadOnlyList<PointD> Interpolate(IReadOnlyList<PointD> points, int samplesPerSegment = 8, double alpha = 0.5)
    {
        var strokes = Interpolate(points.Select(p => new StrokePoint(p.X, p.Y)).ToArray(), samplesPerSegment, alpha);
        return strokes.Select(s => s.Position).ToArray();
    }

    /// <summary>Like <see cref="Interpolate(IReadOnlyList{PointD}, int, double)"/> for stroke samples; pressure is interpolated linearly per segment.</summary>
    /// <param name="points">The samples.</param>
    /// <param name="samplesPerSegment">Samples per segment (≥ 1).</param>
    /// <param name="alpha">The knot exponent.</param>
    /// <returns>The interpolated samples.</returns>
    public static IReadOnlyList<StrokePoint> Interpolate(IReadOnlyList<StrokePoint> points, int samplesPerSegment = 8, double alpha = 0.5)
    {
        ArgumentNullException.ThrowIfNull(points);
        ArgumentOutOfRangeException.ThrowIfLessThan(samplesPerSegment, 1);
        var p = Dedupe(points);
        if (p.Count < 3)
        {
            return p;
        }

        var result = new List<StrokePoint>(((p.Count - 1) * samplesPerSegment) + 1) { p[0] };
        for (var i = 0; i < p.Count - 1; i++)
        {
            var p0 = i == 0 ? Reflect(p[1].Position, p[0].Position) : p[i - 1].Position;
            var p1 = p[i].Position;
            var p2 = p[i + 1].Position;
            var p3 = i + 2 < p.Count ? p[i + 2].Position : Reflect(p[^2].Position, p[^1].Position);
            var t0 = 0.0;
            var t1 = t0 + Knot(p0, p1, alpha);
            var t2 = t1 + Knot(p1, p2, alpha);
            var t3 = t2 + Knot(p2, p3, alpha);
            for (var s = 1; s <= samplesPerSegment; s++)
            {
                var f = (double)s / samplesPerSegment;
                var pressure = p[i].Pressure + ((p[i + 1].Pressure - p[i].Pressure) * f);
                if (s == samplesPerSegment)
                {
                    result.Add(p[i + 1]);
                    continue;
                }

                var t = t1 + ((t2 - t1) * f);
                var pt = Barry(p0, p1, p2, p3, t0, t1, t2, t3, t);
                result.Add(new StrokePoint(pt.X, pt.Y, Math.Clamp(pressure, 0, 1)));
            }
        }

        return result;
    }

    private static List<StrokePoint> Dedupe(IReadOnlyList<StrokePoint> points)
    {
        var list = new List<StrokePoint>(points.Count);
        foreach (var point in points)
        {
            if (list.Count == 0 || list[^1].Position.DistanceTo(point.Position) > 1e-9)
            {
                list.Add(point);
            }
        }

        return list;
    }

    private static PointD Reflect(PointD neighbour, PointD end) => end + (end - neighbour);

    private static double Knot(PointD a, PointD b, double alpha) => Math.Max(Math.Pow(a.DistanceTo(b), alpha), 1e-12);

    // Barry–Goldman pyramidal formulation of the non-uniform Catmull–Rom spline.
    private static PointD Barry(PointD p0, PointD p1, PointD p2, PointD p3, double t0, double t1, double t2, double t3, double t)
    {
        var a1 = Mix(p0, p1, t0, t1, t);
        var a2 = Mix(p1, p2, t1, t2, t);
        var a3 = Mix(p2, p3, t2, t3, t);
        var b1 = Mix(a1, a2, t0, t2, t);
        var b2 = Mix(a2, a3, t1, t3, t);
        return Mix(b1, b2, t1, t2, t);
    }

    private static PointD Mix(PointD a, PointD b, double ta, double tb, double t)
        => (a * ((tb - t) / (tb - ta))) + (b * ((t - ta) / (tb - ta)));
}
