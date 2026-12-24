using System.Numerics;

namespace PreviewClone.Core.Scene3D;

/// <summary>One eye of a stereo pair: its position, right-handed view matrix and reverse-Z off-axis projection.</summary>
/// <param name="Position">The eye position.</param>
/// <param name="View">The world-to-eye matrix.</param>
/// <param name="Projection">The asymmetric reverse-Z projection.</param>
public sealed record StereoEyeView(Vector3 Position, Matrix4x4 View, Matrix4x4 Projection);

/// <summary>
/// Stereo eyes for an Immersive camera (M4-DESIGN §1, spatial HEIC): the eyes sit half the inter-pupillary distance left and
/// right of the centre camera, look in parallel, and use off-axis (asymmetric) frusta that coincide at the convergence plane,
/// so objects there have zero parallax, nearer ones cross (negative parallax) and farther ones diverge.
/// </summary>
public static class StereoCameraRig
{
    /// <summary>Converts millimetres to stage units.</summary>
    /// <param name="millimetres">The length in millimetres.</param>
    /// <param name="metersPerUnit">The stage's metres per unit.</param>
    /// <returns>The length in stage units.</returns>
    public static float MillimetresToStageUnits(double millimetres, double metersPerUnit)
    {
        if (!(metersPerUnit > 0) || !double.IsFinite(metersPerUnit))
        {
            throw new ArgumentOutOfRangeException(nameof(metersPerUnit));
        }

        return (float)(millimetres / 1000.0 / metersPerUnit);
    }

    /// <summary>Computes the left and right eyes.</summary>
    /// <param name="center">The centre camera.</param>
    /// <param name="aspect">The per-eye width / height aspect ratio.</param>
    /// <param name="interocularDistance">The eye separation in stage units (positive).</param>
    /// <param name="convergenceDistance">The zero-parallax distance in stage units; 0 or less uses the target distance.</param>
    /// <returns>The eyes.</returns>
    public static (StereoEyeView Left, StereoEyeView Right) Compute(CameraState center, float aspect, float interocularDistance, float convergenceDistance)
    {
        ArgumentNullException.ThrowIfNull(center);
        if (!(aspect > 0) || !float.IsFinite(aspect))
        {
            throw new ArgumentOutOfRangeException(nameof(aspect));
        }

        if (!(interocularDistance > 0) || !float.IsFinite(interocularDistance))
        {
            throw new ArgumentOutOfRangeException(nameof(interocularDistance), interocularDistance, "The eye separation must be positive.");
        }

        var convergence = convergenceDistance > 0 && float.IsFinite(convergenceDistance) ? convergenceDistance : center.Distance;
        var forward = center.Forward;
        var right = center.Right;
        var up = center.TrueUp;
        var half = interocularDistance * 0.5f;
        var near = center.Near;
        var top = near * MathF.Tan(center.VerticalFovRadians * 0.5f);
        var width = top * aspect;
        var shift = half * near / convergence;
        return (Eye(-1f), Eye(1f));

        StereoEyeView Eye(float side)
        {
            var position = center.Position + (right * (side * half));
            var view = Matrix4x4.CreateLookAt(position, position + forward, up);

            // The convergence window is centred on the centre camera's axis: −side·half from this eye.
            var offset = -side * shift;
            var projection = ReverseZProjection.PerspectiveOffCenter(-width + offset, width + offset, -top, top, near, center.Far);
            return new StereoEyeView(position, view, projection);
        }
    }
}
