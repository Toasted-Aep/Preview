using System.Globalization;

namespace PreviewClone.Core.Geometry;

/// <summary>A point (or 2D vector) in double precision. The coordinate space is defined by the API using it.</summary>
/// <param name="X">The horizontal coordinate.</param>
/// <param name="Y">The vertical coordinate.</param>
public readonly record struct PointD(double X, double Y)
{
    /// <summary>The origin (0, 0).</summary>
    public static PointD Zero => default;

    /// <summary>Gets the Euclidean length of the point interpreted as a vector from the origin.</summary>
    public double Length => Math.Sqrt((X * X) + (Y * Y));

    /// <summary>Gets a value indicating whether both coordinates are finite numbers.</summary>
    public bool IsFinite => double.IsFinite(X) && double.IsFinite(Y);

    /// <summary>Returns this point translated by (<paramref name="dx"/>, <paramref name="dy"/>).</summary>
    /// <param name="dx">The horizontal offset.</param>
    /// <param name="dy">The vertical offset.</param>
    /// <returns>The translated point.</returns>
    public PointD Offset(double dx, double dy) => new(X + dx, Y + dy);

    /// <summary>Returns the Euclidean distance between this point and <paramref name="other"/>.</summary>
    /// <param name="other">The other point.</param>
    /// <returns>The distance.</returns>
    public double DistanceTo(PointD other)
    {
        var dx = other.X - X;
        var dy = other.Y - Y;
        return Math.Sqrt((dx * dx) + (dy * dy));
    }

    /// <summary>Returns <see langword="true"/> when both coordinates differ by at most <paramref name="tolerance"/>.</summary>
    /// <param name="other">The point to compare with.</param>
    /// <param name="tolerance">The absolute tolerance per coordinate.</param>
    /// <returns>Whether the points are approximately equal.</returns>
    public bool IsNear(PointD other, double tolerance = 1e-9)
        => Math.Abs(X - other.X) <= tolerance && Math.Abs(Y - other.Y) <= tolerance;

    /// <summary>Component-wise addition.</summary>
    /// <param name="a">The first operand.</param>
    /// <param name="b">The second operand.</param>
    /// <returns>The sum.</returns>
    public static PointD operator +(PointD a, PointD b) => new(a.X + b.X, a.Y + b.Y);

    /// <summary>Component-wise subtraction.</summary>
    /// <param name="a">The first operand.</param>
    /// <param name="b">The second operand.</param>
    /// <returns>The difference.</returns>
    public static PointD operator -(PointD a, PointD b) => new(a.X - b.X, a.Y - b.Y);

    /// <summary>Scales both coordinates.</summary>
    /// <param name="p">The point.</param>
    /// <param name="factor">The scale factor.</param>
    /// <returns>The scaled point.</returns>
    public static PointD operator *(PointD p, double factor) => new(p.X * factor, p.Y * factor);

    /// <summary>Negates both coordinates.</summary>
    /// <param name="p">The point.</param>
    /// <returns>The negated point.</returns>
    public static PointD operator -(PointD p) => new(-p.X, -p.Y);

    /// <inheritdoc />
    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"({X}, {Y})");
}
