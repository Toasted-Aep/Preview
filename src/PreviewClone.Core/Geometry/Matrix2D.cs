using System.Globalization;

namespace PreviewClone.Core.Geometry;

/// <summary>
/// An affine 3×2 transform in double precision using the row-vector convention of
/// <see cref="System.Numerics.Matrix3x2"/>: a point is transformed as
/// <c>x' = x·M11 + y·M21 + OffsetX</c>, <c>y' = x·M12 + y·M22 + OffsetY</c>, and <c>A * B</c> applies <c>A</c> first,
/// then <c>B</c>.
/// </summary>
/// <remarks>
/// In a y-down space (screen, image) a positive rotation angle turns clockwise, matching PDF <c>/Rotate</c> and EXIF
/// semantics. Rotations by exact multiples of 90° produce exact 0/±1 coefficients (no floating-point residue).
/// </remarks>
public readonly struct Matrix2D : IEquatable<Matrix2D>
{
    /// <summary>Initializes a new matrix from its six coefficients.</summary>
    /// <param name="m11">Row 1, column 1.</param>
    /// <param name="m12">Row 1, column 2.</param>
    /// <param name="m21">Row 2, column 1.</param>
    /// <param name="m22">Row 2, column 2.</param>
    /// <param name="offsetX">Horizontal translation.</param>
    /// <param name="offsetY">Vertical translation.</param>
    public Matrix2D(double m11, double m12, double m21, double m22, double offsetX, double offsetY)
    {
        M11 = m11;
        M12 = m12;
        M21 = m21;
        M22 = m22;
        OffsetX = offsetX;
        OffsetY = offsetY;
    }

    /// <summary>Gets the identity transform.</summary>
    public static Matrix2D Identity { get; } = new(1, 0, 0, 1, 0, 0);

    /// <summary>Gets row 1, column 1.</summary>
    public double M11 { get; }

    /// <summary>Gets row 1, column 2.</summary>
    public double M12 { get; }

    /// <summary>Gets row 2, column 1.</summary>
    public double M21 { get; }

    /// <summary>Gets row 2, column 2.</summary>
    public double M22 { get; }

    /// <summary>Gets the horizontal translation.</summary>
    public double OffsetX { get; }

    /// <summary>Gets the vertical translation.</summary>
    public double OffsetY { get; }

    /// <summary>Gets the determinant of the linear part.</summary>
    public double Determinant => (M11 * M22) - (M12 * M21);

    /// <summary>Gets a value indicating whether this is exactly the identity transform.</summary>
    public bool IsIdentity => M11 == 1 && M12 == 0 && M21 == 0 && M22 == 1 && OffsetX == 0 && OffsetY == 0;

    /// <summary>Gets a value indicating whether the transform can be inverted.</summary>
    public bool IsInvertible
    {
        get
        {
            var det = Determinant;
            return double.IsFinite(det) && Math.Abs(det) > 1e-18;
        }
    }

    /// <summary>Creates a translation.</summary>
    /// <param name="dx">The horizontal offset.</param>
    /// <param name="dy">The vertical offset.</param>
    /// <returns>The transform.</returns>
    public static Matrix2D CreateTranslation(double dx, double dy) => new(1, 0, 0, 1, dx, dy);

    /// <summary>Creates a translation.</summary>
    /// <param name="offset">The offset.</param>
    /// <returns>The transform.</returns>
    public static Matrix2D CreateTranslation(PointD offset) => CreateTranslation(offset.X, offset.Y);

    /// <summary>Creates a scale about the origin.</summary>
    /// <param name="sx">The horizontal factor.</param>
    /// <param name="sy">The vertical factor.</param>
    /// <returns>The transform.</returns>
    public static Matrix2D CreateScale(double sx, double sy) => new(sx, 0, 0, sy, 0, 0);

    /// <summary>Creates a uniform scale about the origin.</summary>
    /// <param name="s">The factor.</param>
    /// <returns>The transform.</returns>
    public static Matrix2D CreateScale(double s) => CreateScale(s, s);

    /// <summary>Creates a scale about <paramref name="center"/>.</summary>
    /// <param name="sx">The horizontal factor.</param>
    /// <param name="sy">The vertical factor.</param>
    /// <param name="center">The fixed point.</param>
    /// <returns>The transform.</returns>
    public static Matrix2D CreateScale(double sx, double sy, PointD center)
        => new(sx, 0, 0, sy, center.X - (sx * center.X), center.Y - (sy * center.Y));

    /// <summary>
    /// Creates a rotation by <paramref name="degrees"/> (clockwise in a y-down space) about <paramref name="center"/>
    /// (the origin when omitted).
    /// </summary>
    /// <param name="degrees">The angle in degrees.</param>
    /// <param name="center">The fixed point, or <see langword="null"/> for the origin.</param>
    /// <returns>The transform.</returns>
    public static Matrix2D CreateRotation(double degrees, PointD? center = null)
    {
        var (sin, cos) = SinCosDegrees(degrees);
        var rotation = new Matrix2D(cos, sin, -sin, cos, 0, 0);
        if (center is not { } c || (c.X == 0 && c.Y == 0))
        {
            return rotation;
        }

        return CreateTranslation(-c.X, -c.Y) * rotation * CreateTranslation(c.X, c.Y);
    }

    /// <summary>Composes two transforms: the result applies <paramref name="a"/> first, then <paramref name="b"/>.</summary>
    /// <param name="a">The first transform.</param>
    /// <param name="b">The second transform.</param>
    /// <returns>The composed transform.</returns>
    public static Matrix2D operator *(Matrix2D a, Matrix2D b) => new(
        (a.M11 * b.M11) + (a.M12 * b.M21),
        (a.M11 * b.M12) + (a.M12 * b.M22),
        (a.M21 * b.M11) + (a.M22 * b.M21),
        (a.M21 * b.M12) + (a.M22 * b.M22),
        (a.OffsetX * b.M11) + (a.OffsetY * b.M21) + b.OffsetX,
        (a.OffsetX * b.M12) + (a.OffsetY * b.M22) + b.OffsetY);

    /// <summary>Exact coefficient equality.</summary>
    /// <param name="left">The first matrix.</param>
    /// <param name="right">The second matrix.</param>
    /// <returns>Whether the matrices are identical.</returns>
    public static bool operator ==(Matrix2D left, Matrix2D right) => left.Equals(right);

    /// <summary>Exact coefficient inequality.</summary>
    /// <param name="left">The first matrix.</param>
    /// <param name="right">The second matrix.</param>
    /// <returns>Whether the matrices differ.</returns>
    public static bool operator !=(Matrix2D left, Matrix2D right) => !left.Equals(right);

    /// <summary>Attempts to invert the transform.</summary>
    /// <param name="inverse">The inverse when the matrix is invertible; otherwise <see cref="Identity"/>.</param>
    /// <returns><see langword="true"/> when the matrix is invertible.</returns>
    public bool TryInvert(out Matrix2D inverse)
    {
        if (!IsInvertible)
        {
            inverse = Identity;
            return false;
        }

        var invDet = 1.0 / Determinant;
        inverse = new Matrix2D(
            M22 * invDet,
            -M12 * invDet,
            -M21 * invDet,
            M11 * invDet,
            ((M21 * OffsetY) - (OffsetX * M22)) * invDet,
            ((OffsetX * M12) - (M11 * OffsetY)) * invDet);
        return true;
    }

    /// <summary>Returns the inverse transform.</summary>
    /// <returns>The inverse.</returns>
    /// <exception cref="InvalidOperationException">The matrix is singular.</exception>
    public Matrix2D Invert()
        => TryInvert(out var inverse) ? inverse : throw new InvalidOperationException("The transform is singular and cannot be inverted.");

    /// <summary>Transforms a point (linear part and translation).</summary>
    /// <param name="point">The point.</param>
    /// <returns>The transformed point.</returns>
    public PointD Transform(PointD point)
        => new((point.X * M11) + (point.Y * M21) + OffsetX, (point.X * M12) + (point.Y * M22) + OffsetY);

    /// <summary>Transforms a vector (linear part only; translation is ignored).</summary>
    /// <param name="vector">The vector.</param>
    /// <returns>The transformed vector.</returns>
    public PointD TransformVector(PointD vector)
        => new((vector.X * M11) + (vector.Y * M21), (vector.X * M12) + (vector.Y * M22));

    /// <summary>Returns the axis-aligned bounding box of the transformed rectangle.</summary>
    /// <param name="rect">The rectangle.</param>
    /// <returns>The bounds of the transformed corners.</returns>
    public RectD TransformBounds(RectD rect)
    {
        var r = rect.Normalize();
        return RectD.BoundingBox([
            Transform(r.TopLeft),
            Transform(r.TopRight),
            Transform(r.BottomLeft),
            Transform(r.BottomRight),
        ]);
    }

    /// <summary>Returns <see langword="true"/> when all coefficients differ by at most <paramref name="tolerance"/>.</summary>
    /// <param name="other">The matrix to compare with.</param>
    /// <param name="tolerance">The absolute tolerance.</param>
    /// <returns>Whether the matrices are approximately equal.</returns>
    public bool IsNear(Matrix2D other, double tolerance = 1e-9)
        => Math.Abs(M11 - other.M11) <= tolerance && Math.Abs(M12 - other.M12) <= tolerance
           && Math.Abs(M21 - other.M21) <= tolerance && Math.Abs(M22 - other.M22) <= tolerance
           && Math.Abs(OffsetX - other.OffsetX) <= tolerance && Math.Abs(OffsetY - other.OffsetY) <= tolerance;

    /// <inheritdoc />
    public bool Equals(Matrix2D other)
        => M11.Equals(other.M11) && M12.Equals(other.M12) && M21.Equals(other.M21) && M22.Equals(other.M22)
           && OffsetX.Equals(other.OffsetX) && OffsetY.Equals(other.OffsetY);

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is Matrix2D other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(M11, M12, M21, M22, OffsetX, OffsetY);

    /// <inheritdoc />
    public override string ToString()
        => string.Create(CultureInfo.InvariantCulture, $"[{M11}, {M12}, {M21}, {M22}, {OffsetX}, {OffsetY}]");

    /// <summary>Sine and cosine of an angle in degrees, exact for multiples of 90°.</summary>
    internal static (double Sin, double Cos) SinCosDegrees(double degrees)
    {
        var normalized = degrees % 360.0;
        if (normalized < 0)
        {
            normalized += 360.0;
        }

        return normalized switch
        {
            0.0 => (0.0, 1.0),
            90.0 => (1.0, 0.0),
            180.0 => (0.0, -1.0),
            270.0 => (-1.0, 0.0),
            _ => Math.SinCos(normalized * Math.PI / 180.0),
        };
    }
}
