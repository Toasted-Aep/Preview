using PreviewClone.Core.Abstractions.Signatures;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Core.Signatures;

/// <summary>High-level pure helpers that build normalised <see cref="VectorSignature"/>s from drawn strokes or traced outlines.</summary>
public static class SignatureGeometry
{
    /// <summary>
    /// Smooths raw drawn strokes (centripetal Catmull–Rom densification, then a Schneider Bézier fit sampled back to a
    /// polyline whose deviation from the spline is at most <paramref name="smoothingTolerance"/> source units) and
    /// normalises them.
    /// </summary>
    /// <param name="rawStrokes">The pointer samples (y-down canvas units).</param>
    /// <param name="name">The signature name.</param>
    /// <param name="baseWidth">The pen width at pressure 1 in canvas units.</param>
    /// <param name="createdAt">The capture time.</param>
    /// <param name="smoothingTolerance">The fitting tolerance in canvas units.</param>
    /// <param name="id">The id, or <see langword="null"/> for a new one.</param>
    /// <returns>The normalised drawn signature (strokes only).</returns>
    /// <exception cref="ArgumentException">No valid samples.</exception>
    public static VectorSignature CreateFromStrokes(
        IReadOnlyList<IReadOnlyList<StrokePoint>> rawStrokes,
        string name,
        double baseWidth,
        DateTimeOffset createdAt,
        double smoothingTolerance = 0.5,
        Guid? id = null)
    {
        ArgumentNullException.ThrowIfNull(rawStrokes);
        var smoothed = new List<SignatureStroke>();
        foreach (var raw in rawStrokes)
        {
            var valid = raw?.Where(p => p.IsValid).ToArray() ?? [];
            if (valid.Length == 0)
            {
                continue;
            }

            smoothed.Add(new SignatureStroke(Smooth(valid, smoothingTolerance)));
        }

        if (smoothed.Count == 0)
        {
            throw new ArgumentException("The signature has no ink.", nameof(rawStrokes));
        }

        var (strokes, bounds, baseline, width) = SignatureNormalizer.Normalize(smoothed, baseWidth);
        return new VectorSignature(id ?? Guid.NewGuid(), name, createdAt, strokes, [], bounds, baseline, SignatureSource.Drawn) { StrokeWidth = width };
    }

    /// <summary>Normalises traced outlines (camera / image pipeline) into a signature.</summary>
    /// <param name="outlines">The outlines in source pixels.</param>
    /// <param name="name">The name.</param>
    /// <param name="source">Camera or Image.</param>
    /// <param name="createdAt">The capture time.</param>
    /// <param name="baselineY">The detected baseline in source pixels, or <see langword="null"/>.</param>
    /// <param name="id">The id, or <see langword="null"/> for a new one.</param>
    /// <returns>The signature (outlines only).</returns>
    public static VectorSignature CreateFromOutlines(IReadOnlyList<BezierContour> outlines, string name, SignatureSource source, DateTimeOffset createdAt, double? baselineY = null, Guid? id = null)
    {
        var (normalized, bounds, baseline) = SignatureNormalizer.Normalize(outlines, baselineY);
        return new VectorSignature(id ?? Guid.NewGuid(), name, createdAt, [], normalized, bounds, baseline, source);
    }

    /// <summary>
    /// Smooths one stroke: Catmull–Rom densification (8 samples per segment, pressure interpolated), a Schneider fit of the
    /// positions at <paramref name="tolerance"/>, and resampling of every Bézier segment (pressure carried by arc length).
    /// </summary>
    /// <param name="points">The samples.</param>
    /// <param name="tolerance">The fitting tolerance.</param>
    /// <returns>The smoothed samples.</returns>
    public static IReadOnlyList<StrokePoint> Smooth(IReadOnlyList<StrokePoint> points, double tolerance)
    {
        ArgumentNullException.ThrowIfNull(points);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(tolerance);
        var dense = CatmullRom.Interpolate(points);
        if (dense.Count < 3)
        {
            return dense;
        }

        var positions = dense.Select(p => p.Position).ToArray();
        var segments = BezierFitter.Fit(positions, tolerance, cornerAngleDegrees: 100);
        if (segments.Count == 0)
        {
            return dense;
        }

        // Cumulative arc length of the dense polyline, to carry pressure onto the resampled curve.
        var cumulative = new double[dense.Count];
        for (var i = 1; i < dense.Count; i++)
        {
            cumulative[i] = cumulative[i - 1] + positions[i].DistanceTo(positions[i - 1]);
        }

        var result = new List<StrokePoint> { dense[0] };
        var travelled = 0.0;
        foreach (var segment in segments)
        {
            var flat = new List<PointD>();
            segment.Flatten(flat, tolerance / 4);
            var previous = segment.P0;
            foreach (var q in flat)
            {
                travelled += previous.DistanceTo(q);
                previous = q;
                result.Add(new StrokePoint(q.X, q.Y, PressureAt(dense, cumulative, travelled)));
            }
        }

        return result;
    }

    private static double PressureAt(IReadOnlyList<StrokePoint> dense, double[] cumulative, double distance)
    {
        var total = cumulative[^1];
        if (total <= 0)
        {
            return dense[0].Pressure;
        }

        var d = Math.Clamp(distance, 0, total);
        var index = Array.BinarySearch(cumulative, d);
        if (index >= 0)
        {
            return dense[index].Pressure;
        }

        index = ~index;
        if (index <= 0)
        {
            return dense[0].Pressure;
        }

        if (index >= dense.Count)
        {
            return dense[^1].Pressure;
        }

        var f = (d - cumulative[index - 1]) / (cumulative[index] - cumulative[index - 1]);
        return Math.Clamp(dense[index - 1].Pressure + ((dense[index].Pressure - dense[index - 1].Pressure) * f), 0, 1);
    }
}
