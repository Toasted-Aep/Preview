using System.Text.Json.Serialization;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Overlay.Model;

/// <summary>The decoration drawn at an end of an arrow.</summary>
public enum ArrowHeadStyle
{
    /// <summary>No decoration.</summary>
    None,

    /// <summary>Two open barbs.</summary>
    OpenArrow,

    /// <summary>A filled triangle.</summary>
    ClosedArrow,

    /// <summary>A filled circle.</summary>
    Circle,

    /// <summary>A filled square.</summary>
    Square,

    /// <summary>A filled diamond.</summary>
    Diamond,

    /// <summary>A short bar perpendicular to the line.</summary>
    Bar,
}

/// <summary>
/// An arrow: straight when <see cref="Control"/> is <see langword="null"/>, otherwise a quadratic Bézier curve through
/// <see cref="Control"/>. The green curve handle sits at the curve midpoint <c>B(0.5)</c>.
/// </summary>
public sealed record ArrowItem : OverlayItem
{
    /// <summary>Gets the tail point.</summary>
    public PointD Start { get; init; }

    /// <summary>Gets the tip point.</summary>
    public PointD End { get; init; }

    /// <summary>Gets the quadratic Bézier control point of a curved arrow, or <see langword="null"/> for a straight arrow.</summary>
    public PointD? Control { get; init; }

    /// <summary>Gets the decoration at <see cref="Start"/>.</summary>
    public ArrowHeadStyle StartHead { get; init; } = ArrowHeadStyle.None;

    /// <summary>Gets the decoration at <see cref="End"/>.</summary>
    public ArrowHeadStyle EndHead { get; init; } = ArrowHeadStyle.ClosedArrow;

    /// <summary>Gets a value indicating whether the arrow is curved.</summary>
    [JsonIgnore]
    public bool IsCurved => Control is not null;

    /// <inheritdoc />
    public override OverlayItemKind Kind => OverlayItemKind.Arrow;

    /// <inheritdoc />
    public override RectD Bounds
    {
        get
        {
            if (Control is not { } c)
            {
                return RectD.FromPoints(Start, End);
            }

            // Bounds of a quadratic Bézier: endpoints plus the per-axis extremum when it lies inside (0, 1).
            var bounds = RectD.FromPoints(Start, End);
            var tx = QuadExtremumT(Start.X, c.X, End.X);
            var ty = QuadExtremumT(Start.Y, c.Y, End.Y);
            if (tx is { } t1)
            {
                bounds = bounds.Union(PointOnCurve(t1));
            }

            if (ty is { } t2)
            {
                bounds = bounds.Union(PointOnCurve(t2));
            }

            return bounds;
        }
    }

    /// <inheritdoc />
    public override bool HasBoundsHandles => false;

    /// <summary>Gets the point on the arrow at the midpoint parameter (where the curve handle is drawn).</summary>
    [JsonIgnore]
    public PointD Midpoint => PointOnCurve(0.5);

    /// <summary>Returns the point at parameter <paramref name="t"/> ∈ [0, 1] along the arrow.</summary>
    /// <param name="t">The curve parameter.</param>
    /// <returns>The point.</returns>
    public PointD PointOnCurve(double t)
    {
        if (Control is not { } c)
        {
            return new PointD(Start.X + ((End.X - Start.X) * t), Start.Y + ((End.Y - Start.Y) * t));
        }

        var u = 1 - t;
        return new PointD(
            (u * u * Start.X) + (2 * u * t * c.X) + (t * t * End.X),
            (u * u * Start.Y) + (2 * u * t * c.Y) + (t * t * End.Y));
    }

    /// <summary>Returns the (unnormalised) tangent direction at parameter <paramref name="t"/>.</summary>
    /// <param name="t">The curve parameter.</param>
    /// <returns>The tangent vector.</returns>
    public PointD TangentAt(double t)
    {
        if (Control is not { } c)
        {
            return End - Start;
        }

        var a = (c - Start) * (2 * (1 - t));
        var b = (End - c) * (2 * t);
        var tangent = a + b;
        return tangent.Length > 1e-12 ? tangent : End - Start;
    }

    /// <summary>Returns the control point that makes the curve pass through <paramref name="midpoint"/> at t = 0.5.</summary>
    /// <param name="start">The tail.</param>
    /// <param name="end">The tip.</param>
    /// <param name="midpoint">The desired curve midpoint.</param>
    /// <returns>The control point.</returns>
    public static PointD ControlForMidpoint(PointD start, PointD end, PointD midpoint)
        => new((2 * midpoint.X) - ((start.X + end.X) / 2), (2 * midpoint.Y) - ((start.Y + end.Y) / 2));

    /// <inheritdoc />
    public override OverlayItem Transform(Matrix2D transform) => this with
    {
        Start = transform.Transform(Start),
        End = transform.Transform(End),
        Control = Control is { } c ? transform.Transform(c) : null,
    };

    private static double? QuadExtremumT(double p0, double p1, double p2)
    {
        var denominator = p0 - (2 * p1) + p2;
        if (Math.Abs(denominator) < 1e-12)
        {
            return null;
        }

        var t = (p0 - p1) / denominator;
        return t > 0 && t < 1 ? t : null;
    }
}
