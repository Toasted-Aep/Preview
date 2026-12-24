using System.Text.Json.Serialization;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Overlay.Model;

/// <summary>
/// A star with <see cref="PointCount"/> points inscribed in <see cref="Rect"/>. The inner radius ratio is edited with a
/// green handle on the first inner vertex.
/// </summary>
public sealed record StarItem : OverlayItem
{
    /// <summary>The fewest points a star can have.</summary>
    public const int MinPointCount = 3;

    /// <summary>The most points a star can have.</summary>
    public const int MaxPointCount = 24;

    /// <summary>The smallest inner radius ratio.</summary>
    public const double MinInnerRadiusRatio = 0.1;

    /// <summary>The largest inner radius ratio.</summary>
    public const double MaxInnerRadiusRatio = 0.95;

    private readonly RectD _rect;
    private readonly int _pointCount = 5;
    private readonly double _innerRadiusRatio = 0.5;
    private readonly double _rotationDegrees = -90;

    /// <summary>Gets the bounding rectangle of the ellipse through the outer points (always normalised).</summary>
    public RectD Rect
    {
        get => _rect;
        init => _rect = value.Normalize();
    }

    /// <summary>Gets the number of points, clamped to [<see cref="MinPointCount"/>, <see cref="MaxPointCount"/>].</summary>
    public int PointCount
    {
        get => _pointCount;
        init => _pointCount = Math.Clamp(value, MinPointCount, MaxPointCount);
    }

    /// <summary>
    /// Gets the inner radius as a fraction of the outer radius, clamped to
    /// [<see cref="MinInnerRadiusRatio"/>, <see cref="MaxInnerRadiusRatio"/>].
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not finite.</exception>
    public double InnerRadiusRatio
    {
        get => _innerRadiusRatio;
        init => _innerRadiusRatio = double.IsFinite(value)
            ? Math.Clamp(value, MinInnerRadiusRatio, MaxInnerRadiusRatio)
            : throw new ArgumentOutOfRangeException(nameof(value), value, "The inner radius ratio must be finite.");
    }

    /// <summary>
    /// Gets the angle of the first outer point in degrees, normalised to (-180, 180], measured in document space from +X
    /// towards +Y (-90 points to the top of an image; +90 points to the top of an unrotated PDF page).
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not finite.</exception>
    public double RotationDegrees
    {
        get => _rotationDegrees;
        init => _rotationDegrees = double.IsFinite(value) ? NormalizeDegrees(value) : throw new ArgumentOutOfRangeException(nameof(value), value, "The rotation must be finite.");
    }

    /// <inheritdoc />
    public override OverlayItemKind Kind => OverlayItemKind.Star;

    /// <inheritdoc />
    public override RectD Bounds => Rect;

    /// <summary>Gets the centre of the star.</summary>
    [JsonIgnore]
    public PointD Center => Rect.Center;

    /// <summary>Gets the first inner vertex (where the inner-radius handle sits).</summary>
    [JsonIgnore]
    public PointD FirstInnerVertex
    {
        get
        {
            var angle = (RotationDegrees * Math.PI / 180) + (Math.PI / PointCount);
            var c = Center;
            return new PointD(
                c.X + (Rect.Width / 2 * InnerRadiusRatio * Math.Cos(angle)),
                c.Y + (Rect.Height / 2 * InnerRadiusRatio * Math.Sin(angle)));
        }
    }

    /// <summary>Returns the 2 x <see cref="PointCount"/> outline vertices, alternating outer and inner points.</summary>
    /// <returns>The vertices.</returns>
    public IReadOnlyList<PointD> GetVertices()
    {
        var n = PointCount;
        var result = new PointD[2 * n];
        var c = Center;
        var rx = Rect.Width / 2;
        var ry = Rect.Height / 2;
        var start = RotationDegrees * Math.PI / 180;
        for (var i = 0; i < 2 * n; i++)
        {
            var angle = start + (i * Math.PI / n);
            var r = i % 2 == 0 ? 1.0 : InnerRadiusRatio;
            result[i] = new PointD(c.X + (rx * r * Math.Cos(angle)), c.Y + (ry * r * Math.Sin(angle)));
        }

        return result;
    }

    /// <inheritdoc />
    public override OverlayItem Transform(Matrix2D transform)
    {
        var mapped = MapRect(Rect, transform);
        var rx = Rect.Width / 2;
        var ry = Rect.Height / 2;
        var newRx = mapped.Width / 2;
        var newRy = mapped.Height / 2;
        var rotation = RotationDegrees;
        if (rx > 0 && ry > 0 && newRx > 0 && newRy > 0)
        {
            // Keep the first point on the same feature: map its direction vector and re-express it in the new radii,
            // which also mirrors the star correctly when a resize flips it.
            var theta = RotationDegrees * Math.PI / 180;
            var v = transform.TransformVector(new PointD(rx * Math.Cos(theta), ry * Math.Sin(theta)));
            rotation = Math.Atan2(v.Y / newRy, v.X / newRx) * 180 / Math.PI;
        }

        return this with { Rect = mapped, RotationDegrees = rotation };
    }

    private static double NormalizeDegrees(double degrees)
    {
        var d = degrees % 360;
        if (d <= -180)
        {
            d += 360;
        }
        else if (d > 180)
        {
            d -= 360;
        }

        return d;
    }
}
