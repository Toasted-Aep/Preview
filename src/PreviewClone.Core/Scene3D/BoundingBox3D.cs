using System.Numerics;

namespace PreviewClone.Core.Scene3D;

/// <summary>An axis-aligned bounding box in 3D (stage units). <see cref="Empty"/> contains nothing.</summary>
/// <param name="Min">The minimum corner.</param>
/// <param name="Max">The maximum corner.</param>
public readonly record struct BoundingBox3D(Vector3 Min, Vector3 Max)
{
    /// <summary>Gets the empty box (min = +∞, max = −∞); including a point makes it that point.</summary>
    public static BoundingBox3D Empty { get; } = new(new Vector3(float.PositiveInfinity), new Vector3(float.NegativeInfinity));

    /// <summary>Gets a value indicating whether the box contains no point.</summary>
    public bool IsEmpty => !(Min.X <= Max.X && Min.Y <= Max.Y && Min.Z <= Max.Z);

    /// <summary>Gets a value indicating whether the box is non-empty and every coordinate is finite.</summary>
    public bool IsFinite => !IsEmpty && float.IsFinite(Min.X) && float.IsFinite(Min.Y) && float.IsFinite(Min.Z)
                            && float.IsFinite(Max.X) && float.IsFinite(Max.Y) && float.IsFinite(Max.Z);

    /// <summary>Gets the centre (zero for an empty box).</summary>
    public Vector3 Center => IsEmpty ? Vector3.Zero : (Min + Max) * 0.5f;

    /// <summary>Gets the extent along each axis (zero for an empty box).</summary>
    public Vector3 Size => IsEmpty ? Vector3.Zero : Max - Min;

    /// <summary>Gets the radius of the bounding sphere around <see cref="Center"/> (half the diagonal).</summary>
    public float Radius => IsEmpty ? 0f : (Max - Min).Length() * 0.5f;

    /// <summary>Returns the bounds of a set of points (<see cref="Empty"/> for none; non-finite points are skipped).</summary>
    /// <param name="points">The points.</param>
    /// <returns>The bounds.</returns>
    public static BoundingBox3D FromPoints(ReadOnlySpan<Vector3> points)
    {
        var min = new Vector3(float.PositiveInfinity);
        var max = new Vector3(float.NegativeInfinity);
        foreach (var p in points)
        {
            if (float.IsFinite(p.X) && float.IsFinite(p.Y) && float.IsFinite(p.Z))
            {
                min = Vector3.Min(min, p);
                max = Vector3.Max(max, p);
            }
        }

        return new BoundingBox3D(min, max);
    }

    /// <summary>Returns the box grown to contain <paramref name="point"/>.</summary>
    /// <param name="point">The point.</param>
    /// <returns>The grown box.</returns>
    public BoundingBox3D Include(Vector3 point) => new(Vector3.Min(Min, point), Vector3.Max(Max, point));

    /// <summary>Returns the smallest box containing both boxes.</summary>
    /// <param name="other">The other box.</param>
    /// <returns>The union.</returns>
    public BoundingBox3D Union(BoundingBox3D other)
        => IsEmpty ? other : other.IsEmpty ? this : new BoundingBox3D(Vector3.Min(Min, other.Min), Vector3.Max(Max, other.Max));

    /// <summary>Returns whether the point lies inside or on the box.</summary>
    /// <param name="point">The point.</param>
    /// <returns>Whether the box contains the point.</returns>
    public bool Contains(Vector3 point)
        => point.X >= Min.X && point.Y >= Min.Y && point.Z >= Min.Z && point.X <= Max.X && point.Y <= Max.Y && point.Z <= Max.Z;

    /// <summary>Returns the axis-aligned bounds of this box transformed by an affine matrix (row-vector convention).</summary>
    /// <param name="matrix">The affine transform.</param>
    /// <returns>The transformed bounds (<see cref="Empty"/> stays empty).</returns>
    public BoundingBox3D Transform(Matrix4x4 matrix)
    {
        if (IsEmpty)
        {
            return this;
        }

        // Arvo's method: the translation plus, per output axis, the min/max contribution of each input axis.
        var translation = matrix.Translation;
        var min = translation;
        var max = translation;
        Span<float> rowMin = [Min.X, Min.Y, Min.Z];
        Span<float> rowMax = [Max.X, Max.Y, Max.Z];
        for (var i = 0; i < 3; i++)
        {
            var row = i switch
            {
                0 => new Vector3(matrix.M11, matrix.M12, matrix.M13),
                1 => new Vector3(matrix.M21, matrix.M22, matrix.M23),
                _ => new Vector3(matrix.M31, matrix.M32, matrix.M33),
            };
            var a = row * rowMin[i];
            var b = row * rowMax[i];
            min += Vector3.Min(a, b);
            max += Vector3.Max(a, b);
        }

        return new BoundingBox3D(min, max);
    }
}
