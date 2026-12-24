using System.Numerics;

namespace PreviewClone.Core.Coordinates;

/// <summary>A ray in 3D world space (metres).</summary>
/// <param name="Origin">The start point.</param>
/// <param name="Direction">The unit direction.</param>
public readonly record struct Ray3D(Vector3 Origin, Vector3 Direction)
{
    /// <summary>Returns the point at parameter <paramref name="t"/> (<c>Origin + t·Direction</c>).</summary>
    /// <param name="t">The distance along the ray.</param>
    /// <returns>The point.</returns>
    public Vector3 PointAt(float t) => Origin + (Direction * t);
}
