using PreviewClone.Core.Abstractions.Signatures;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Core.Signatures;

/// <summary>
/// The pressure → width curve: <c>width = baseWidth × (MinFactor + (1 − MinFactor) × pressure^Gamma)</c>, pressure clamped
/// to [0, 1].
/// </summary>
/// <param name="MinFactor">The width at pressure 0 as a fraction of the base width, in [0, 1].</param>
/// <param name="Gamma">The response exponent (&gt; 0; &lt; 1 widens light strokes).</param>
public sealed record PressureWidthOptions(double MinFactor = 0.35, double Gamma = 0.8)
{
    /// <summary>Gets the default curve.</summary>
    public static PressureWidthOptions Default { get; } = new();

    /// <summary>Gets the minimum factor (validated to [0, 1]).</summary>
    public double MinFactor { get; init; } = MinFactor is >= 0 and <= 1 ? MinFactor : throw new ArgumentOutOfRangeException(nameof(MinFactor), MinFactor, "The minimum factor must be in [0, 1].");

    /// <summary>Gets the exponent (validated positive).</summary>
    public double Gamma { get; init; } = Gamma > 0 && double.IsFinite(Gamma) ? Gamma : throw new ArgumentOutOfRangeException(nameof(Gamma), Gamma, "The exponent must be positive.");

    /// <summary>Returns the width for a pressure.</summary>
    /// <param name="baseWidth">The width at pressure 1.</param>
    /// <param name="pressure">The pressure.</param>
    /// <returns>The width.</returns>
    public double Width(double baseWidth, double pressure)
        => baseWidth * (MinFactor + ((1 - MinFactor) * Math.Pow(Math.Clamp(pressure, 0, 1), Gamma)));
}

/// <summary>
/// Expands a pressure stroke into a filled closed outline (M3-DESIGN §1): left/right offsets by half the pressure width
/// along the averaged normals, round caps at both ends, then an error-bounded Bézier fit of the outline polygon. A single
/// sample becomes a circular dot.
/// </summary>
public static class StrokeOutliner
{
    private const int CapSegments = 8;

    /// <summary>Expands a stroke.</summary>
    /// <param name="points">The samples (at least one).</param>
    /// <param name="baseWidth">The width at pressure 1 (&gt; 0).</param>
    /// <param name="options">The pressure curve, or <see langword="null"/> for <see cref="PressureWidthOptions.Default"/>.</param>
    /// <param name="tolerance">The Bézier fitting tolerance (&gt; 0).</param>
    /// <returns>The closed outline.</returns>
    public static BezierContour Expand(IReadOnlyList<StrokePoint> points, double baseWidth, PressureWidthOptions? options = null, double tolerance = 0.002)
    {
        ArgumentNullException.ThrowIfNull(points);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(baseWidth);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(tolerance);
        options ??= PressureWidthOptions.Default;
        var p = new List<StrokePoint>(points.Count);
        var minStep = baseWidth * 0.05;
        foreach (var s in points)
        {
            if (p.Count == 0 || p[^1].Position.DistanceTo(s.Position) > minStep)
            {
                p.Add(s);
            }
        }

        if (p.Count == 0)
        {
            throw new ArgumentException("A stroke needs at least one sample.", nameof(points));
        }

        if (p.Count == 1)
        {
            return Circle(p[0].Position, options.Width(baseWidth, p[0].Pressure) / 2);
        }

        var n = p.Count;
        var left = new PointD[n];
        var right = new PointD[n];
        var half = new double[n];
        for (var i = 0; i < n; i++)
        {
            var prev = p[Math.Max(i - 1, 0)].Position;
            var next = p[Math.Min(i + 1, n - 1)].Position;
            var tangent = Unit(next - prev);
            var normal = new PointD(-tangent.Y, tangent.X);
            half[i] = options.Width(baseWidth, p[i].Pressure) / 2;
            left[i] = p[i].Position + (normal * half[i]);
            right[i] = p[i].Position - (normal * half[i]);
        }

        var outline = new List<PointD>((2 * n) + (2 * CapSegments));
        outline.AddRange(left);
        AddCap(outline, p[^1].Position, left[^1], half[^1]);
        for (var i = n - 1; i >= 0; i--)
        {
            outline.Add(right[i]);
        }

        AddCap(outline, p[0].Position, right[0], half[0]);
        return BezierFitter.FitClosed(outline, tolerance, cornerAngleDegrees: 150);
    }

    /// <summary>Returns a circle as a four-segment Bézier contour (κ = 0.5523).</summary>
    /// <param name="center">The centre.</param>
    /// <param name="radius">The radius (&gt; 0).</param>
    /// <returns>The contour.</returns>
    public static BezierContour Circle(PointD center, double radius)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(radius);
        const double Kappa = 0.5522847498;
        var k = radius * Kappa;
        var (cx, cy, r) = (center.X, center.Y, radius);
        return new BezierContour(
        [
            new CubicBezier(new(cx + r, cy), new(cx + r, cy + k), new(cx + k, cy + r), new(cx, cy + r)),
            new CubicBezier(new(cx, cy + r), new(cx - k, cy + r), new(cx - r, cy + k), new(cx - r, cy)),
            new CubicBezier(new(cx - r, cy), new(cx - r, cy - k), new(cx - k, cy - r), new(cx, cy - r)),
            new CubicBezier(new(cx, cy - r), new(cx + k, cy - r), new(cx + r, cy - k), new(cx + r, cy)),
        ]);
    }

    // A semicircle from `from` (on the stroke's left/right edge) around `center`, rotating towards the other edge.
    private static void AddCap(List<PointD> outline, PointD center, PointD from, double radius)
    {
        var start = Math.Atan2(from.Y - center.Y, from.X - center.X);
        for (var k = 1; k < CapSegments; k++)
        {
            var angle = start - (Math.PI * k / CapSegments);
            outline.Add(new PointD(center.X + (radius * Math.Cos(angle)), center.Y + (radius * Math.Sin(angle))));
        }
    }

    private static PointD Unit(PointD v)
    {
        var length = v.Length;
        return length > 1e-12 ? v * (1 / length) : new PointD(1, 0);
    }
}
