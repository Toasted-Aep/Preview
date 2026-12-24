using System.Numerics;

namespace PreviewClone.Core.Scene3D;

/// <summary>
/// A 3D Gaussian splat cloud in its prim's local space. Values are already activated: linear scales, unit quaternions,
/// opacities in [0, 1]. Spherical-harmonic coefficients are stored per splat, coefficient-major with RGB interleaved:
/// <c>ShCoefficients[(i·K + k)·3 + c]</c> for splat <c>i</c>, coefficient <c>k</c> &lt; <c>K = (degree+1)²</c> and channel
/// <c>c</c>; coefficient 0 is the DC term (see <see cref="SplatMath.EvaluateSh"/>).
/// </summary>
public sealed class SceneSplatCloud
{
    /// <summary>Initializes and validates a splat cloud.</summary>
    /// <param name="primPath">The prim path.</param>
    /// <param name="positions">The centres.</param>
    /// <param name="scales">The linear per-axis standard deviations.</param>
    /// <param name="rotations">The rotations (normalised here when not unit length).</param>
    /// <param name="opacities">The opacities in [0, 1].</param>
    /// <param name="shDegree">The spherical-harmonic degree, 0–3.</param>
    /// <param name="shCoefficients">The coefficients (<c>count · (degree+1)² · 3</c> floats).</param>
    /// <exception cref="ArgumentException">The arrays are inconsistent or a value is out of range.</exception>
    public SceneSplatCloud(
        string primPath,
        Vector3[] positions,
        Vector3[] scales,
        Quaternion[] rotations,
        float[] opacities,
        int shDegree,
        float[] shCoefficients)
    {
        PrimPath = ScenePath.Validate(primPath, nameof(primPath));
        ArgumentNullException.ThrowIfNull(positions);
        ArgumentNullException.ThrowIfNull(scales);
        ArgumentNullException.ThrowIfNull(rotations);
        ArgumentNullException.ThrowIfNull(opacities);
        ArgumentNullException.ThrowIfNull(shCoefficients);
        if (shDegree is < 0 or > SplatMath.MaxShDegree)
        {
            throw new ArgumentOutOfRangeException(nameof(shDegree), shDegree, "The SH degree must be 0–3.");
        }

        var count = positions.Length;
        if (scales.Length != count || rotations.Length != count || opacities.Length != count)
        {
            throw new ArgumentException("Positions, scales, rotations and opacities must have the same length.", nameof(positions));
        }

        if ((long)shCoefficients.Length != (long)count * SplatMath.ShCoefficientCount(shDegree) * 3)
        {
            throw new ArgumentException($"{count} splats of SH degree {shDegree} need {(long)count * SplatMath.ShCoefficientCount(shDegree) * 3} coefficients.", nameof(shCoefficients));
        }

        for (var i = 0; i < count; i++)
        {
            var o = opacities[i];
            if (!(o is >= 0f and <= 1f))
            {
                throw new ArgumentOutOfRangeException(nameof(opacities), o, $"Opacity {i} is outside [0, 1].");
            }

            var s = scales[i];
            if (!(s.X >= 0 && s.Y >= 0 && s.Z >= 0 && float.IsFinite(s.X) && float.IsFinite(s.Y) && float.IsFinite(s.Z)))
            {
                throw new ArgumentOutOfRangeException(nameof(scales), s, $"Scale {i} must be finite and non-negative.");
            }

            var q = rotations[i];
            var length = q.Length();
            if (!(length > 1e-12f) || !float.IsFinite(length))
            {
                throw new ArgumentOutOfRangeException(nameof(rotations), q, $"Rotation {i} is degenerate.");
            }

            if (MathF.Abs(length - 1f) > 1e-4f)
            {
                rotations[i] = Quaternion.Normalize(q);
            }
        }

        Positions = positions;
        Scales = scales;
        Rotations = rotations;
        Opacities = opacities;
        ShDegree = shDegree;
        ShCoefficients = shCoefficients;
        Bounds = BoundingBox3D.FromPoints(positions);
    }

    /// <summary>Gets the prim path.</summary>
    public string PrimPath { get; }

    /// <summary>Gets the number of splats.</summary>
    public int Count => Positions.Length;

    /// <summary>Gets the centres.</summary>
    public Vector3[] Positions { get; }

    /// <summary>Gets the linear scales (standard deviations per local axis).</summary>
    public Vector3[] Scales { get; }

    /// <summary>Gets the unit rotations (xyzw).</summary>
    public Quaternion[] Rotations { get; }

    /// <summary>Gets the opacities in [0, 1].</summary>
    public float[] Opacities { get; }

    /// <summary>Gets the spherical-harmonic degree (0–3).</summary>
    public int ShDegree { get; }

    /// <summary>Gets the SH coefficients (layout in the type remarks).</summary>
    public float[] ShCoefficients { get; }

    /// <summary>Gets the bounds of the centres.</summary>
    public BoundingBox3D Bounds { get; }

    /// <summary>Returns the coefficients of one splat (<c>(degree+1)² · 3</c> floats).</summary>
    /// <param name="index">The splat index.</param>
    /// <returns>The coefficients.</returns>
    public ReadOnlySpan<float> GetShCoefficients(int index)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, Count);
        var stride = SplatMath.ShCoefficientCount(ShDegree) * 3;
        return ShCoefficients.AsSpan(index * stride, stride);
    }
}
