using System.Numerics;

namespace PreviewClone.Core.Scene3D;

/// <summary>A symmetric 3×3 matrix (a 3D covariance).</summary>
/// <param name="XX">Element (0,0).</param>
/// <param name="XY">Elements (0,1) and (1,0).</param>
/// <param name="XZ">Elements (0,2) and (2,0).</param>
/// <param name="YY">Element (1,1).</param>
/// <param name="YZ">Elements (1,2) and (2,1).</param>
/// <param name="ZZ">Element (2,2).</param>
public readonly record struct SymmetricMatrix3(float XX, float XY, float XZ, float YY, float YZ, float ZZ);

/// <summary>A 2D screen-space covariance in pixels² (symmetric 2×2).</summary>
/// <param name="A">Element (0,0) — variance along x.</param>
/// <param name="B">Elements (0,1) and (1,0).</param>
/// <param name="C">Element (1,1) — variance along y.</param>
public readonly record struct Covariance2D(float A, float B, float C)
{
    /// <summary>Gets the determinant.</summary>
    public float Determinant => (A * C) - (B * B);

    /// <summary>Gets the inverse (the conic used by the splat fragment shader), or zero when singular.</summary>
    public Covariance2D Conic
    {
        get
        {
            var det = Determinant;
            if (!(det > 0f))
            {
                return default;
            }

            var inv = 1f / det;
            return new Covariance2D(C * inv, -B * inv, A * inv);
        }
    }

    /// <summary>Gets the larger eigenvalue.</summary>
    public float MaxEigenvalue
    {
        get
        {
            var mid = 0.5f * (A + C);
            return mid + MathF.Sqrt(MathF.Max(0.1f, (mid * mid) - Determinant));
        }
    }

    /// <summary>Gets the screen radius in pixels that covers 3 standard deviations (rounded up, as in 3DGS).</summary>
    public int Radius3Sigma => (int)MathF.Ceiling(3f * MathF.Sqrt(MaxEigenvalue));

    // Prints the stored elements only: the synthesized printer would recurse through Conic (itself a Covariance2D) forever.
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append(System.Globalization.CultureInfo.InvariantCulture, $"A = {A}, B = {B}, C = {C}");
        return true;
    }
}

/// <summary>
/// The 3D Gaussian splatting maths shared by the GPU rasteriser, the raytracer's composite and the tests (Kerbl et al. 2023,
/// "3D Gaussian Splatting for Real-Time Radiance Field Rendering"): covariance from scale and rotation, EWA projection through
/// the Jacobian of the perspective projection, the conic and footprint, and spherical-harmonic colour up to degree 3 with the
/// reference constants.
/// </summary>
public static class SplatMath
{
    /// <summary>The highest supported SH degree.</summary>
    public const int MaxShDegree = 3;

    /// <summary>The degree-0 SH constant <c>1 / (2√π)</c>.</summary>
    public const float ShC0 = 0.28209479177387814f;

    /// <summary>The degree-1 SH constant <c>√3 / (2√π)</c>.</summary>
    public const float ShC1 = 0.4886025119029199f;

    /// <summary>The default low-pass dilation added to the 2D covariance diagonal, in pixels².</summary>
    public const float DefaultLowPassPixels2 = 0.3f;

    /// <summary>The alpha below which a splat fragment is discarded (1/255).</summary>
    public const float MinAlpha = 1f / 255f;

    /// <summary>The largest alpha of a splat fragment.</summary>
    public const float MaxAlpha = 0.99f;

    private static readonly float[] s_c2 = [1.0925484305920792f, -1.0925484305920792f, 0.31539156525252005f, -1.0925484305920792f, 0.5462742152960396f];

    private static readonly float[] s_c3 = [-0.5900435899266435f, 2.890611442640554f, -0.4570457994644658f, 0.3731763325901154f, -0.4570457994644658f, 1.445305721320277f, -0.5900435899266435f];

    /// <summary>Gets the degree-2 SH constants.</summary>
    public static ReadOnlySpan<float> ShC2 => s_c2;

    /// <summary>Gets the degree-3 SH constants.</summary>
    public static ReadOnlySpan<float> ShC3 => s_c3;

    /// <summary>Returns the number of SH coefficients per channel for a degree: <c>(degree + 1)²</c>.</summary>
    /// <param name="degree">The degree, 0–3.</param>
    /// <returns>The count.</returns>
    public static int ShCoefficientCount(int degree)
        => degree is >= 0 and <= MaxShDegree ? (degree + 1) * (degree + 1) : throw new ArgumentOutOfRangeException(nameof(degree), degree, "The SH degree must be 0–3.");

    /// <summary>
    /// Returns the SH degree implied by the number of 3DGS PLY <c>f_rest_*</c> properties (0, 9, 24 or 45), or
    /// <see langword="null"/> for any other count.
    /// </summary>
    /// <param name="restCount">The number of <c>f_rest_*</c> properties.</param>
    /// <returns>The degree.</returns>
    public static int? DegreeFromRestCount(int restCount) => restCount switch
    {
        0 => 0,
        9 => 1,
        24 => 2,
        45 => 3,
        _ => null,
    };

    /// <summary>The logistic function used to activate stored 3DGS opacities.</summary>
    /// <param name="x">The logit.</param>
    /// <returns>The opacity in (0, 1).</returns>
    public static float Sigmoid(float x) => 1f / (1f + MathF.Exp(-x));

    /// <summary>Returns the RGB of a DC-only splat (<c>0.5 + C0 · f_dc</c>).</summary>
    /// <param name="dc">The DC coefficients.</param>
    /// <returns>The colour.</returns>
    public static Vector3 DcToColor(Vector3 dc) => new Vector3(0.5f) + (ShC0 * dc);

    /// <summary>Returns the rotation matrix of a unit quaternion in the column-vector convention (<c>R[row, column]</c>).</summary>
    /// <param name="q">The quaternion (xyzw).</param>
    /// <returns>The 3×3 rotation, row-major: <c>[r00, r01, r02, r10, …, r22]</c>.</returns>
    public static float[] RotationMatrix3(Quaternion q)
    {
        q = Quaternion.Normalize(q);
        float x = q.X, y = q.Y, z = q.Z, w = q.W;
        return
        [
            1f - (2f * ((y * y) + (z * z))), 2f * ((x * y) - (w * z)), 2f * ((x * z) + (w * y)),
            2f * ((x * y) + (w * z)), 1f - (2f * ((x * x) + (z * z))), 2f * ((y * z) - (w * x)),
            2f * ((x * z) - (w * y)), 2f * ((y * z) + (w * x)), 1f - (2f * ((x * x) + (y * y))),
        ];
    }

    /// <summary>Returns the 3D covariance <c>Σ = R·S·Sᵀ·Rᵀ</c> of a splat in its local space.</summary>
    /// <param name="scale">The linear scale (standard deviations).</param>
    /// <param name="rotation">The rotation.</param>
    /// <returns>The covariance.</returns>
    public static SymmetricMatrix3 Covariance3D(Vector3 scale, Quaternion rotation)
    {
        var r = RotationMatrix3(rotation);
        var s2 = new Vector3(scale.X * scale.X, scale.Y * scale.Y, scale.Z * scale.Z);
        float E(int i, int j) => (r[(i * 3) + 0] * s2.X * r[(j * 3) + 0]) + (r[(i * 3) + 1] * s2.Y * r[(j * 3) + 1]) + (r[(i * 3) + 2] * s2.Z * r[(j * 3) + 2]);
        return new SymmetricMatrix3(E(0, 0), E(0, 1), E(0, 2), E(1, 1), E(1, 2), E(2, 2));
    }

    /// <summary>
    /// Projects a 3D covariance to screen space: <c>Σ' = J·W·Σ·Wᵀ·Jᵀ</c>, where <c>W</c> is the rotation of the (right-handed,
    /// −Z forward) view matrix and <c>J</c> the Jacobian of the pixel projection at the splat's view-space position, plus a
    /// low-pass dilation on the diagonal. As in the reference implementation the position used by the Jacobian is clamped to
    /// 1.3× the field of view so off-screen splats stay stable.
    /// </summary>
    /// <param name="covariance">The world-space covariance.</param>
    /// <param name="view">The world-to-view matrix (row-vector convention).</param>
    /// <param name="viewPosition">The splat centre in view space (z negative in front of the camera).</param>
    /// <param name="focalX">The horizontal focal length in pixels (<c>width / (2·tan(fovX/2))</c>).</param>
    /// <param name="focalY">The vertical focal length in pixels.</param>
    /// <param name="tanHalfFovX">tan of half the horizontal field of view.</param>
    /// <param name="tanHalfFovY">tan of half the vertical field of view.</param>
    /// <param name="lowPassPixels2">The dilation added to the diagonal.</param>
    /// <returns>The screen covariance (pixels², y down).</returns>
    public static Covariance2D ProjectCovariance(
        SymmetricMatrix3 covariance,
        Matrix4x4 view,
        Vector3 viewPosition,
        float focalX,
        float focalY,
        float tanHalfFovX,
        float tanHalfFovY,
        float lowPassPixels2 = DefaultLowPassPixels2)
    {
        var depth = -viewPosition.Z;
        if (!(depth > 0f))
        {
            throw new ArgumentOutOfRangeException(nameof(viewPosition), viewPosition, "The splat must be in front of the camera.");
        }

        var limX = 1.3f * tanHalfFovX;
        var limY = 1.3f * tanHalfFovY;
        var tx = Math.Clamp(viewPosition.X / depth, -limX, limX) * depth;
        var ty = Math.Clamp(viewPosition.Y / depth, -limY, limY) * depth;
        var jacobian = Jacobian(new Vector3(tx, ty, viewPosition.Z), focalX, focalY);

        // Column-vector view rotation W[i, j] = view[j, i] (System.Numerics stores row vectors).
        Span<float> w = [view.M11, view.M21, view.M31, view.M12, view.M22, view.M32, view.M13, view.M23, view.M33];
        Span<float> sigma = [covariance.XX, covariance.XY, covariance.XZ, covariance.XY, covariance.YY, covariance.YZ, covariance.XZ, covariance.YZ, covariance.ZZ];

        // T = J·W (2×3), Σ' = T·Σ·Tᵀ.
        Span<float> t = stackalloc float[6];
        for (var i = 0; i < 2; i++)
        {
            for (var j = 0; j < 3; j++)
            {
                t[(i * 3) + j] = (jacobian[(i * 3) + 0] * w[0 + j]) + (jacobian[(i * 3) + 1] * w[3 + j]) + (jacobian[(i * 3) + 2] * w[6 + j]);
            }
        }

        Span<float> ts = stackalloc float[6];
        for (var i = 0; i < 2; i++)
        {
            for (var j = 0; j < 3; j++)
            {
                ts[(i * 3) + j] = (t[(i * 3) + 0] * sigma[0 + j]) + (t[(i * 3) + 1] * sigma[3 + j]) + (t[(i * 3) + 2] * sigma[6 + j]);
            }
        }

        return new Covariance2D(Element(ts, t, 0, 0) + lowPassPixels2, Element(ts, t, 0, 1), Element(ts, t, 1, 1) + lowPassPixels2);

        static float Element(ReadOnlySpan<float> ts, ReadOnlySpan<float> t, int i, int j)
            => (ts[(i * 3) + 0] * t[(j * 3) + 0]) + (ts[(i * 3) + 1] * t[(j * 3) + 1]) + (ts[(i * 3) + 2] * t[(j * 3) + 2]);
    }

    /// <summary>
    /// Returns the Jacobian (row-major 2×3) of the pixel projection <c>u = fx·x/d</c>, <c>v = −fy·y/d</c> (y down) at a
    /// view-space position with depth <c>d = −z</c>.
    /// </summary>
    /// <param name="viewPosition">The view-space position (z negative in front).</param>
    /// <param name="focalX">The horizontal focal length in pixels.</param>
    /// <param name="focalY">The vertical focal length in pixels.</param>
    /// <returns><c>[∂u/∂x, ∂u/∂y, ∂u/∂z, ∂v/∂x, ∂v/∂y, ∂v/∂z]</c>.</returns>
    public static float[] Jacobian(Vector3 viewPosition, float focalX, float focalY)
    {
        var d = -viewPosition.Z;
        if (!(d > 0f))
        {
            throw new ArgumentOutOfRangeException(nameof(viewPosition));
        }

        var d2 = d * d;
        return
        [
            focalX / d, 0f, focalX * viewPosition.X / d2,
            0f, -focalY / d, -focalY * viewPosition.Y / d2,
        ];
    }

    /// <summary>Returns the Gaussian alpha at a pixel offset from the splat centre, clamped to <see cref="MaxAlpha"/>; 0 below <see cref="MinAlpha"/>.</summary>
    /// <param name="opacity">The splat opacity.</param>
    /// <param name="conic">The inverse 2D covariance.</param>
    /// <param name="dx">The x offset in pixels.</param>
    /// <param name="dy">The y offset in pixels.</param>
    /// <returns>The alpha.</returns>
    public static float GaussianAlpha(float opacity, Covariance2D conic, float dx, float dy)
    {
        var power = (-0.5f * ((conic.A * dx * dx) + (conic.C * dy * dy))) - (conic.B * dx * dy);
        if (power > 0f)
        {
            return 0f;
        }

        var alpha = MathF.Min(MaxAlpha, opacity * MathF.Exp(power));
        return alpha < MinAlpha ? 0f : alpha;
    }

    /// <summary>
    /// Evaluates the view-dependent colour of a splat: the SH expansion in the unit direction from the camera to the splat,
    /// plus 0.5, clamped at 0 (reference 3DGS convention).
    /// </summary>
    /// <param name="degree">The SH degree, 0–3.</param>
    /// <param name="coefficients">The coefficients, <c>(degree+1)²</c> RGB triples (coefficient-major).</param>
    /// <param name="direction">The direction from the camera to the splat (normalised here).</param>
    /// <returns>The linear RGB colour.</returns>
    public static Vector3 EvaluateSh(int degree, ReadOnlySpan<float> coefficients, Vector3 direction)
    {
        var count = ShCoefficientCount(degree);
        if (coefficients.Length < count * 3)
        {
            throw new ArgumentException($"Degree {degree} needs {count * 3} coefficients.", nameof(coefficients));
        }

        var length = direction.Length();
        var dir = length > 0f ? direction / length : Vector3.UnitZ;

        var result = ShC0 * C(coefficients, 0);
        if (degree > 0)
        {
            float x = dir.X, y = dir.Y, z = dir.Z;
            result += (-ShC1 * y * C(coefficients, 1)) + (ShC1 * z * C(coefficients, 2)) - (ShC1 * x * C(coefficients, 3));
            if (degree > 1)
            {
                float xx = x * x, yy = y * y, zz = z * z, xy = x * y, yz = y * z, xz = x * z;
                result += (s_c2[0] * xy * C(coefficients, 4))
                          + (s_c2[1] * yz * C(coefficients, 5))
                          + (s_c2[2] * ((2f * zz) - xx - yy) * C(coefficients, 6))
                          + (s_c2[3] * xz * C(coefficients, 7))
                          + (s_c2[4] * (xx - yy) * C(coefficients, 8));
                if (degree > 2)
                {
                    result += (s_c3[0] * y * ((3f * xx) - yy) * C(coefficients, 9))
                              + (s_c3[1] * xy * z * C(coefficients, 10))
                              + (s_c3[2] * y * ((4f * zz) - xx - yy) * C(coefficients, 11))
                              + (s_c3[3] * z * ((2f * zz) - (3f * xx) - (3f * yy)) * C(coefficients, 12))
                              + (s_c3[4] * x * ((4f * zz) - xx - yy) * C(coefficients, 13))
                              + (s_c3[5] * z * (xx - yy) * C(coefficients, 14))
                              + (s_c3[6] * x * (xx - (3f * yy)) * C(coefficients, 15));
                }
            }
        }

        result += new Vector3(0.5f);
        return Vector3.Max(result, Vector3.Zero);
    }

    private static Vector3 C(ReadOnlySpan<float> coefficients, int k) => new(coefficients[k * 3], coefficients[(k * 3) + 1], coefficients[(k * 3) + 2]);
}
