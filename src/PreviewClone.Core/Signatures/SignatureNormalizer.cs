using PreviewClone.Core.Abstractions.Signatures;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Core.Signatures;

/// <summary>
/// Maps captured signature geometry into the normalised <see cref="VectorSignature"/> space: uniform scale so the ink height
/// is 1.0, translation so the ink starts at x = 0 and the baseline lands on y = 0.75. When no baseline is known it is
/// assumed at 75 % of the ink height (the ink then spans y ∈ [0, 1]).
/// </summary>
public static class SignatureNormalizer
{
    /// <summary>Returns the source → normalised transform for ink bounds and an optional source baseline.</summary>
    /// <param name="inkBounds">The ink bounds in source units (y-down; height &gt; 0).</param>
    /// <param name="baselineY">The baseline y in source units, or <see langword="null"/>.</param>
    /// <returns>The transform.</returns>
    /// <exception cref="ArgumentException">The bounds have no height or are not finite.</exception>
    public static Matrix2D ComputeTransform(RectD inkBounds, double? baselineY)
    {
        var b = inkBounds.Normalize();
        if (!(b.Height > 0) || !double.IsFinite(b.Height) || !double.IsFinite(b.Width) || !double.IsFinite(b.X) || !double.IsFinite(b.Y))
        {
            throw new ArgumentException("The ink bounds must be finite with a positive height.", nameof(inkBounds));
        }

        var s = VectorSignature.NormalizedHeight / b.Height;
        var baseline = baselineY is { } y && double.IsFinite(y) ? y : b.Top + (VectorSignature.NormalizedBaseline * b.Height);
        return Matrix2D.CreateTranslation(-b.Left, -baseline)
            * Matrix2D.CreateScale(s)
            * Matrix2D.CreateTranslation(0, VectorSignature.NormalizedBaseline);
    }

    /// <summary>
    /// Estimates the baseline of drawn strokes: the 85th percentile of y over the strokes resampled at equal arc length
    /// (descenders are a small share of the ink, so the percentile sits on the writing line).
    /// </summary>
    /// <param name="strokes">The strokes (y-down).</param>
    /// <returns>The baseline y, or <see langword="null"/> without ink.</returns>
    public static double? EstimateBaseline(IReadOnlyList<IReadOnlyList<PointD>> strokes)
    {
        ArgumentNullException.ThrowIfNull(strokes);
        var all = strokes.SelectMany(s => s).ToArray();
        if (all.Length == 0)
        {
            return null;
        }

        var bounds = RectD.BoundingBox(all);
        var step = Math.Max(bounds.Height, bounds.Width) / 200;
        if (!(step > 0))
        {
            return bounds.Bottom;
        }

        var ys = new List<double>();
        foreach (var stroke in strokes)
        {
            if (stroke.Count == 0)
            {
                continue;
            }

            ys.Add(stroke[0].Y);
            var carry = 0.0;
            for (var i = 1; i < stroke.Count; i++)
            {
                var a = stroke[i - 1];
                var b = stroke[i];
                var length = a.DistanceTo(b);
                var t = step - carry;
                while (t <= length)
                {
                    ys.Add(a.Y + ((b.Y - a.Y) * (t / length)));
                    t += step;
                }

                carry = length - (t - step);
            }
        }

        ys.Sort();
        return ys[(int)Math.Round(0.85 * (ys.Count - 1))];
    }

    /// <summary>Normalises strokes; widths are scaled with the geometry.</summary>
    /// <param name="strokes">The strokes in source units.</param>
    /// <param name="baseWidth">The stroke width at pressure 1 in source units.</param>
    /// <param name="baselineY">The source baseline, or <see langword="null"/> to estimate it (<see cref="EstimateBaseline"/>).</param>
    /// <returns>The normalised strokes, their bounds (centre lines), the baseline (0.75) and the normalised width.</returns>
    /// <exception cref="ArgumentException">No ink, or the ink has no height (a perfectly horizontal line uses its width as height).</exception>
    public static (IReadOnlyList<SignatureStroke> Strokes, RectD Bounds, double Baseline, double StrokeWidth) Normalize(
        IReadOnlyList<SignatureStroke> strokes, double baseWidth, double? baselineY = null)
    {
        ArgumentNullException.ThrowIfNull(strokes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(baseWidth);
        var points = strokes.SelectMany(s => s.Points).Select(p => p.Position).ToArray();
        if (points.Length == 0)
        {
            throw new ArgumentException("The signature has no ink.", nameof(strokes));
        }

        var bounds = InkBox(RectD.BoundingBox(points), baseWidth);
        baselineY ??= EstimateBaseline(strokes.Select(s => (IReadOnlyList<PointD>)s.Points.Select(p => p.Position).ToArray()).ToArray());
        var m = ComputeTransform(bounds, baselineY);
        var result = strokes.Select(s => new SignatureStroke(s.Points.Select(p =>
        {
            var q = m.Transform(p.Position);
            return new StrokePoint(q.X, q.Y, p.Pressure);
        }).ToArray())).ToArray();
        return (result, m.TransformBounds(bounds), VectorSignature.NormalizedBaseline, baseWidth * m.M11);
    }

    /// <summary>Normalises filled outlines.</summary>
    /// <param name="outlines">The outlines in source units.</param>
    /// <param name="baselineY">The source baseline, or <see langword="null"/> (75 % of the ink height).</param>
    /// <returns>The normalised outlines, their bounds and the baseline (0.75).</returns>
    public static (IReadOnlyList<BezierContour> Outlines, RectD Bounds, double Baseline) Normalize(IReadOnlyList<BezierContour> outlines, double? baselineY = null)
    {
        ArgumentNullException.ThrowIfNull(outlines);
        if (outlines.Count == 0)
        {
            throw new ArgumentException("The signature has no ink.", nameof(outlines));
        }

        var bounds = TightBounds(outlines);
        var m = ComputeTransform(bounds, baselineY);
        var result = outlines.Select(o => o.Transform(m)).ToArray();
        return (result, m.TransformBounds(bounds), VectorSignature.NormalizedBaseline);
    }

    /// <summary>Returns the bounds of the flattened outlines (tighter than the control-point bounds).</summary>
    /// <param name="outlines">The outlines.</param>
    /// <returns>The bounds.</returns>
    public static RectD TightBounds(IReadOnlyList<BezierContour> outlines)
    {
        ArgumentNullException.ThrowIfNull(outlines);
        var size = outlines.Select(o => Math.Max(o.ControlBounds.Width, o.ControlBounds.Height)).DefaultIfEmpty(1).Max();
        var tolerance = Math.Max(size * 1e-4, 1e-9);
        return RectD.BoundingBox(outlines.SelectMany(o => o.Flatten(tolerance)));
    }

    private static RectD InkBox(RectD bounds, double baseWidth)
        => bounds.Height > 0 ? bounds : bounds.Inflate(0, Math.Max(baseWidth, bounds.Width * 0.01) / 2);
}
