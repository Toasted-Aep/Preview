using System.Globalization;

namespace PreviewClone.Core.Geometry;

/// <summary>A cubic Bézier segment (Milestone 3: signature outlines, vector stamp appearances).</summary>
/// <param name="P0">The start point.</param>
/// <param name="P1">The first control point.</param>
/// <param name="P2">The second control point.</param>
/// <param name="P3">The end point.</param>
public readonly record struct CubicBezier(PointD P0, PointD P1, PointD P2, PointD P3)
{
    /// <summary>Gets a value indicating whether every point is finite.</summary>
    public bool IsFinite => P0.IsFinite && P1.IsFinite && P2.IsFinite && P3.IsFinite;

    /// <summary>Gets the bounding box of the control polygon (always contains the curve).</summary>
    public RectD ControlBounds => RectD.BoundingBox([P0, P1, P2, P3]);

    /// <summary>Creates a straight segment (controls at one and two thirds) so polygons can be stored as Bézier paths.</summary>
    /// <param name="from">The start point.</param>
    /// <param name="to">The end point.</param>
    /// <returns>The segment.</returns>
    public static CubicBezier Line(PointD from, PointD to)
        => new(from, from + ((to - from) * (1.0 / 3)), from + ((to - from) * (2.0 / 3)), to);

    /// <summary>Evaluates the curve at parameter <paramref name="t"/> (de Casteljau / Bernstein form).</summary>
    /// <param name="t">The parameter in [0, 1].</param>
    /// <returns>The point.</returns>
    public PointD Evaluate(double t)
    {
        var u = 1 - t;
        var b0 = u * u * u;
        var b1 = 3 * u * u * t;
        var b2 = 3 * u * t * t;
        var b3 = t * t * t;
        return new PointD(
            (b0 * P0.X) + (b1 * P1.X) + (b2 * P2.X) + (b3 * P3.X),
            (b0 * P0.Y) + (b1 * P1.Y) + (b2 * P2.Y) + (b3 * P3.Y));
    }

    /// <summary>Evaluates the first derivative at <paramref name="t"/>.</summary>
    /// <param name="t">The parameter in [0, 1].</param>
    /// <returns>The derivative vector.</returns>
    public PointD Derivative(double t)
    {
        var u = 1 - t;
        return ((P1 - P0) * (3 * u * u)) + ((P2 - P1) * (6 * u * t)) + ((P3 - P2) * (3 * t * t));
    }

    /// <summary>Evaluates the second derivative at <paramref name="t"/>.</summary>
    /// <param name="t">The parameter in [0, 1].</param>
    /// <returns>The second derivative vector.</returns>
    public PointD SecondDerivative(double t)
        => ((P2 - (P1 * 2) + P0) * (6 * (1 - t))) + ((P3 - (P2 * 2) + P1) * (6 * t));

    /// <summary>Returns the segment with every point transformed.</summary>
    /// <param name="matrix">The transform.</param>
    /// <returns>The transformed segment.</returns>
    public CubicBezier Transform(Matrix2D matrix)
        => new(matrix.Transform(P0), matrix.Transform(P1), matrix.Transform(P2), matrix.Transform(P3));

    /// <summary>Returns the same curve traversed backwards.</summary>
    /// <returns>The reversed segment.</returns>
    public CubicBezier Reverse() => new(P3, P2, P1, P0);

    /// <summary>
    /// Appends a polyline approximation (excluding <see cref="P0"/>, including <see cref="P3"/>) whose deviation from the
    /// curve is at most about <paramref name="tolerance"/>.
    /// </summary>
    /// <param name="output">Receives the points.</param>
    /// <param name="tolerance">The maximum chord deviation (&gt; 0).</param>
    public void Flatten(List<PointD> output, double tolerance)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(tolerance);

        // Wang's formula: n = sqrt(sqrt(dd) * 3 / (4 * tol)), dd = max second-difference length.
        var d1 = (P0 - (P1 * 2) + P2).Length;
        var d2 = (P1 - (P2 * 2) + P3).Length;
        var dd = Math.Max(d1, d2);
        var n = (int)Math.Clamp(Math.Ceiling(Math.Sqrt(6 * dd / (8 * tolerance))), 1, 1024);
        for (var i = 1; i <= n; i++)
        {
            output.Add(i == n ? P3 : Evaluate((double)i / n));
        }
    }

    /// <inheritdoc />
    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"C[{P0} {P1} {P2} {P3}]");
}
