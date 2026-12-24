using System.Numerics;

namespace PreviewClone.Core.Scene3D;

/// <summary>
/// A prim's local transform in the <c>UsdGeomXformCommonAPI</c> form: <c>xformOpOrder = [translate, translate:pivot,
/// rotateXYZ, scale, !invert!translate:pivot]</c>. In the row-vector convention the local matrix is
/// <c>P⁻¹ · S · Rx · Ry · Rz · P · T</c> (USD applies the last op first), with rotations in degrees, right-handed.
/// </summary>
/// <param name="Translate">The translation (<c>xformOp:translate</c>).</param>
/// <param name="RotateXyzDegrees">The rotation in degrees about X, then Y, then Z (<c>xformOp:rotateXYZ</c>).</param>
/// <param name="Scale">The scale (<c>xformOp:scale</c>).</param>
/// <param name="Pivot">The pivot (<c>xformOp:translate:pivot</c>).</param>
public readonly record struct TransformTrs(Vector3 Translate, Vector3 RotateXyzDegrees, Vector3 Scale, Vector3 Pivot)
{
    private const float DegreesToRadians = MathF.PI / 180f;
    private const float RadiansToDegrees = 180f / MathF.PI;

    /// <summary>Gets the identity transform (unit scale, zero pivot).</summary>
    public static TransformTrs Identity { get; } = new(Vector3.Zero, Vector3.Zero, Vector3.One, Vector3.Zero);

    /// <summary>Gets the pivot position in the parent's space (where the gizmo is drawn before the parent transform).</summary>
    public Vector3 PivotInParentSpace => Pivot + Translate;

    /// <summary>Returns the rotation matrix of XYZ Euler angles in degrees (<c>Rx · Ry · Rz</c>, row vectors).</summary>
    /// <param name="degrees">The angles.</param>
    /// <returns>The rotation.</returns>
    public static Matrix4x4 RotationMatrix(Vector3 degrees)
        => Matrix4x4.CreateRotationX(degrees.X * DegreesToRadians)
           * Matrix4x4.CreateRotationY(degrees.Y * DegreesToRadians)
           * Matrix4x4.CreateRotationZ(degrees.Z * DegreesToRadians);

    /// <summary>
    /// Extracts XYZ Euler angles in degrees from a pure rotation matrix (<c>Rx · Ry · Rz</c>). In gimbal lock (Y = ±90°) the
    /// Z angle is set to 0. When <paramref name="reference"/> is given, the equivalent triple closest to it is returned, so
    /// angles stay continuous while dragging.
    /// </summary>
    /// <param name="rotation">The rotation (upper 3×3 used).</param>
    /// <param name="reference">The angles to stay close to, or <see langword="null"/>.</param>
    /// <returns>The angles in degrees.</returns>
    public static Vector3 EulerXyzFromRotation(Matrix4x4 rotation, Vector3? reference = null)
    {
        // |cos Y| from the first row is far better conditioned than cos(asin(sin Y)) next to the poles, where float noise in
        // M13 would otherwise leave a tiny but non-zero cos Y and make the X/Z atan2 pair meaningless.
        var sinY = -rotation.M13;
        var cosY = MathF.Sqrt((rotation.M11 * rotation.M11) + (rotation.M12 * rotation.M12));
        var y = MathF.Atan2(sinY, cosY);
        float x;
        float z;
        if (cosY > 1e-5f)
        {
            x = MathF.Atan2(rotation.M23, rotation.M33);
            z = MathF.Atan2(rotation.M12, rotation.M11);
        }
        else
        {
            // Gimbal lock: only X − Z (Y = +90°) or X + Z (Y = −90°) is defined. Keep the reference Z (continuity while
            // dragging through the pole) and solve X; without a reference Z is 0.
            var combined = MathF.Atan2(-rotation.M32, rotation.M22);
            z = reference is { } zr ? zr.Z * DegreesToRadians : 0f;
            x = sinY > 0f ? combined + z : combined - z;
        }

        var primary = new Vector3(x, y, z) * RadiansToDegrees;
        if (reference is not { } r)
        {
            return primary;
        }

        var alternative = new Vector3(primary.X + 180f, 180f - primary.Y, primary.Z + 180f);
        var a = NearestEquivalent(primary, r);
        var b = NearestEquivalent(alternative, r);
        return Vector3.DistanceSquared(a, r) <= Vector3.DistanceSquared(b, r) ? a : b;
    }

    /// <summary>Decomposes a local matrix for a given pivot (pass the prim's current pivot to keep it).</summary>
    /// <param name="local">The local matrix (row-vector convention, affine).</param>
    /// <param name="pivot">The pivot to keep.</param>
    /// <param name="referenceRotation">The rotation to stay close to (see <see cref="EulerXyzFromRotation"/>), or <see langword="null"/>.</param>
    /// <returns>The transform.</returns>
    /// <exception cref="ArgumentException">The matrix has shear or is degenerate.</exception>
    public static TransformTrs FromMatrix(Matrix4x4 local, Vector3 pivot = default, Vector3? referenceRotation = null)
    {
        var linear = local with { M41 = 0f, M42 = 0f, M43 = 0f };
        if (!Matrix4x4.Decompose(linear, out var scale, out var rotation, out _))
        {
            throw new ArgumentException("The matrix cannot be decomposed into scale and rotation (shear or zero scale).", nameof(local));
        }

        var euler = EulerXyzFromRotation(Matrix4x4.CreateFromQuaternion(rotation), referenceRotation);

        // Translation row of P⁻¹·L·P·T is −p·L + p + t.
        var translate = local.Translation + Vector3.Transform(pivot, linear) - pivot;
        return new TransformTrs(translate, euler, scale, pivot);
    }

    /// <summary>Composes the local matrix <c>P⁻¹ · S · R · P · T</c>.</summary>
    /// <returns>The matrix.</returns>
    public Matrix4x4 ToMatrix()
        => Matrix4x4.CreateTranslation(-Pivot)
           * Matrix4x4.CreateScale(Scale)
           * RotationMatrix(RotateXyzDegrees)
           * Matrix4x4.CreateTranslation(Pivot)
           * Matrix4x4.CreateTranslation(Translate);

    /// <summary>
    /// Returns a copy with a new pivot and a compensating translation, so the prim does not move (Adjust Pivot; Reset Pivot
    /// passes zero).
    /// </summary>
    /// <param name="newPivot">The new pivot.</param>
    /// <returns>The transform.</returns>
    public TransformTrs WithPivotPreservingPlacement(Vector3 newPivot)
    {
        var linear = Matrix4x4.CreateScale(Scale) * RotationMatrix(RotateXyzDegrees);
        var shift = newPivot - Pivot;
        return this with { Pivot = newPivot, Translate = Translate + Vector3.Transform(shift, linear) - shift };
    }

    /// <summary>
    /// Returns a copy moved so the prim moves by <paramref name="worldDelta"/> in world space under a parent transform
    /// (a world-space gizmo drag): the local translation changes by the delta mapped through the inverse parent.
    /// </summary>
    /// <param name="parentWorld">The parent's world matrix.</param>
    /// <param name="worldDelta">The world move.</param>
    /// <returns>The transform.</returns>
    /// <exception cref="ArgumentException">The parent matrix is singular.</exception>
    public TransformTrs TranslatedInWorld(Matrix4x4 parentWorld, Vector3 worldDelta)
    {
        if (!Matrix4x4.Invert(parentWorld, out var inverse))
        {
            throw new ArgumentException("The parent transform is singular.", nameof(parentWorld));
        }

        return this with { Translate = Translate + Vector3.TransformNormal(worldDelta, inverse) };
    }

    /// <summary>
    /// Returns a copy rotated by <paramref name="degrees"/> about an axis through the pivot. The axis is expressed in the
    /// parent's space (world gizmo orientation; map a world axis with <see cref="WorldAxisToParent"/>) or, when
    /// <paramref name="axisIsLocal"/> is set, in the prim's rotated local frame (local gizmo orientation).
    /// </summary>
    /// <param name="axis">The rotation axis.</param>
    /// <param name="degrees">The angle (right-handed).</param>
    /// <param name="axisIsLocal">Whether the axis is in the prim's local frame.</param>
    /// <returns>The transform (Euler angles kept continuous with the current ones).</returns>
    public TransformTrs RotatedAboutAxis(Vector3 axis, float degrees, bool axisIsLocal = false)
    {
        if (axis.LengthSquared() < 1e-20f)
        {
            throw new ArgumentException("The rotation axis must not be zero.", nameof(axis));
        }

        var delta = Matrix4x4.CreateFromAxisAngle(Vector3.Normalize(axis), degrees * DegreesToRadians);
        var current = RotationMatrix(RotateXyzDegrees);
        var rotated = axisIsLocal ? delta * current : current * delta;
        return this with { RotateXyzDegrees = EulerXyzFromRotation(rotated, RotateXyzDegrees) };
    }

    /// <summary>Maps a world-space direction into the parent's space (ignores translation; renormalised).</summary>
    /// <param name="parentWorld">The parent's world matrix.</param>
    /// <param name="worldAxis">The world direction.</param>
    /// <returns>The unit direction in the parent's space.</returns>
    /// <exception cref="ArgumentException">The parent matrix is singular.</exception>
    public static Vector3 WorldAxisToParent(Matrix4x4 parentWorld, Vector3 worldAxis)
    {
        if (!Matrix4x4.Invert(parentWorld, out var inverse))
        {
            throw new ArgumentException("The parent transform is singular.", nameof(parentWorld));
        }

        return Vector3.Normalize(Vector3.TransformNormal(worldAxis, inverse));
    }

    /// <summary>Returns the pivot's world position under a parent (<c>(pivot + translate) · parentWorld</c>).</summary>
    /// <param name="parentWorld">The parent's world matrix.</param>
    /// <returns>The world pivot.</returns>
    public Vector3 WorldPivot(Matrix4x4 parentWorld) => Vector3.Transform(PivotInParentSpace, parentWorld);

    private static Vector3 NearestEquivalent(Vector3 angles, Vector3 reference)
        => new(Nearest(angles.X, reference.X), Nearest(angles.Y, reference.Y), Nearest(angles.Z, reference.Z));

    private static float Nearest(float angle, float reference)
        => angle + (360f * MathF.Round((reference - angle) / 360f));
}
